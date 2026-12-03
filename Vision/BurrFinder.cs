using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace NoCodeVision.Vision;

/// <summary>一处毛刺：原图坐标下的外接框 + 凸起高度 + 面积（都按原图像素）。</summary>
public sealed record BurrSpot(double X, double Y, double W, double H, double Height, double Area);

/// <summary>找毛刺的参数。</summary>
public sealed class BurrParam
{
    /// <summary>凸起多高才算毛刺（原图像素）。</summary>
    public double MinHeight { get; set; } = 10;

    /// <summary>比这小的凸起当噪点扔掉（原图像素²）。</summary>
    public double MinArea { get; set; } = 80;

    /// <summary>标准轮廓允许的正常偏差（原图像素）：两张零件轮廓天然会差几个像素，留点余量。</summary>
    public double Tolerance { get; set; } = 5;

    /// <summary>只看框起来的那块（null = 整张图）。</summary>
    public Rect? Roi { get; set; }
}

/// <summary>
/// 找毛刺：拿一张标准（OK）件当基准，比两张图的零件轮廓。
/// 做法：各自找零件外轮廓 → 按面积归一化到同一尺度（再试 4 个 90° 方向对齐）→
/// 当前件比标准轮廓「多出来」的那一小块就是毛刺（冲压披锋、切边毛边），
/// 再用距离变换量它凸起多高、面积多大。免训练，不吃光照，只认形状。
/// </summary>
public static class BurrFinder
{
    /// <summary>归一化画布边长。</summary>
    private const int Canon = 512;

    /// <summary>零件面积归一化后对应的边长（占画布 512 里的一块）。</summary>
    private const double CanonPart = 220;

    public static (List<BurrSpot> spots, Mat overlay, string note) Find(Mat current, Mat golden, BurrParam p)
    {
        var spots = new List<BurrSpot>();
        var outMat = new Mat();
        if (current == null || current.Empty() || golden == null || golden.Empty())
            return (spots, outMat, "没有图");

        using var curGray = ToGray(current);
        using var goldGray0 = ToGray(golden);
        using var goldGray = new Mat();
        if (goldGray0.Size() != curGray.Size())
            Cv2.Resize(goldGray0, goldGray, curGray.Size(), 0, 0, InterpolationFlags.Area);
        else
            goldGray0.CopyTo(goldGray);

        // 标准件轮廓：归一化到画布
        if (!NormalizePart(goldGray, out var goldMask, out _, out _))
            return (spots, ToBgr(current), "标准图里没找到零件轮廓");

        // 当前件轮廓：同样归一化，再挑一个和标准最贴合的 90° 方向
        if (!NormalizePart(curGray, out var curMask, out var curM, out double curScale))
            return (spots, ToBgr(current), "当前图里没找到零件轮廓");

        // 选最贴合的摆放：零件可能翻面（镜像）+ 4 个 90° 方向，共 8 种
        int bestK = 0;
        int bestMirror = 0;
        long bestXor = long.MaxValue;
        using var rotMask = new Mat();
        for (int mir = 0; mir < 2; mir++)
        {
            using var mm = new Mat();
            if (mir == 0) curMask.CopyTo(mm);
            else Cv2.Flip(curMask, mm, FlipMode.Y);

            for (int k = 0; k < 4; k++)
            {
                using var tmp = Rotate90(mm, k);
                using var xor = new Mat();
                Cv2.BitwiseXor(goldMask, tmp, xor);
                long x = Cv2.CountNonZero(xor);
                if (x < bestXor) { bestXor = x; bestK = k; bestMirror = mir; }
            }
        }
        {
            using var mm = new Mat();
            if (bestMirror == 0) curMask.CopyTo(mm);
            else Cv2.Flip(curMask, mm, FlipMode.Y);
            Rotate90(mm, bestK).CopyTo(rotMask);
        }

        // 姿态细化：拍照片时零件会有几度偏转、大小也有一点出入，
        // 绕画布中心再搜一圈小角度/小缩放/小平移，选和标准轮廓最贴的，免得把整体错位当成毛刺。
        var refineM = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
        refineM.Set(0, 0, 1.0);
        refineM.Set(1, 1, 1.0);
        double bestScore = bestXor;
        var bestMask = rotMask.Clone();
        foreach (double da in new[] { -12.0, -8.0, -4.0, 0.0, 4.0, 8.0, 12.0 })
        foreach (double ds in new[] { 0.92, 0.96, 1.0, 1.04, 1.08 })
        foreach (double dx in new[] { -6.0, -3.0, 0.0, 3.0, 6.0 })
        foreach (double dy in new[] { -6.0, -3.0, 0.0, 3.0, 6.0 })
        {
            if (da == 0 && ds == 1 && dx == 0 && dy == 0) continue;
            var r = Cv2.GetRotationMatrix2D(new Point2f(Canon / 2f, Canon / 2f), da, ds);
            r.At<double>(0, 2) += dx;
            r.At<double>(1, 2) += dy;
            using var cand = new Mat();
            Cv2.WarpAffine(rotMask, cand, r, new Size(Canon, Canon),
                InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
            using var xr = new Mat();
            Cv2.BitwiseXor(goldMask, cand, xr);
            double sc = Cv2.CountNonZero(xr);
            if (sc < bestScore)
            {
                bestScore = sc;
                bestMask.Dispose();
                bestMask = cand.Clone();
                r.CopyTo(refineM);
            }
            r.Dispose();
        }
        bestMask.CopyTo(rotMask);
        bestMask.Dispose();

        // 细化后的总缩放（1 个画布像素 = 1/(curScale*refineScale) 个原图像素）
        double refineScale = Math.Sqrt(refineM.At<double>(0, 0) * refineM.At<double>(0, 0)
                                     + refineM.At<double>(0, 1) * refineM.At<double>(0, 1));
        if (refineScale < 1e-3) refineScale = 1;
        double totalScale = curScale * refineScale;

        // 当前件「超出标准轮廓」的部分：标准轮廓先按容差放宽一点，避免边缘几个像素的抖动全算毛刺
        int tol = Math.Max(1, (int)Math.Round(Math.Clamp(p.Tolerance, 0, 50) * totalScale));
        using var growKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(tol * 2 + 1, tol * 2 + 1));
        using var goldGrow = new Mat();
        Cv2.Dilate(goldMask, goldGrow, growKernel);
        using var notGold = new Mat();
        Cv2.BitwiseNot(goldGrow, notGold);
        using var extra = new Mat();
        Cv2.BitwiseAnd(rotMask, notGold, extra);

        // 先框定检测范围：只在零件「外轮廓」附近找。
        // 零件内部的槽/缺口离外轮廓远，里面的轮廓差异不算毛刺（否则会识别到零件外面去）。
        using var dtInside = new Mat();
        Cv2.DistanceTransform(rotMask, dtInside, DistanceTypes.L2, DistanceTransformMasks.Mask3);
        using var dt8 = new Mat();
        dtInside.ConvertTo(dt8, MatType.CV_8UC1);
        int band = (int)Math.Max(12, tol * 4);
        using var inBand = new Mat();
        Cv2.Threshold(dt8, inBand, band, 255, ThresholdTypes.BinaryInv);
        Cv2.BitwiseAnd(extra, inBand, extra);

        if (Cv2.CountNonZero(extra) == 0)
        {
            using var empty = ToBgr(current);
            empty.CopyTo(outMat);
            WriteLabel(outMat, 0, 0);
            return (spots, outMat, "轮廓和标准一致，没找到毛刺");
        }

        var invM = new Mat();
        Cv2.InvertAffineTransform(curM, invM);
        var invRefine = new Mat();
        Cv2.InvertAffineTransform(refineM, invRefine);
        double minAreaCanon = Math.Max(1.0, p.MinArea) * totalScale * totalScale;

        // 毛刺的红色轮廓（已映射回原图坐标）
        var outlines = new List<Point[]>();

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int n = Cv2.ConnectedComponentsWithStats(extra, labels, stats, centroids, PixelConnectivity.Connectivity8);
        for (int i = 1; i < n; i++)
        {
            int x = stats.At<int>(i, 0);
            int y = stats.At<int>(i, 1);
            int w = stats.At<int>(i, 2);
            int h = stats.At<int>(i, 3);
            int area = stats.At<int>(i, 4);
            if (w < 2 || h < 2 || area < minAreaCanon) continue;

            // 太长的条带、太大的块，多半是两张图整体没对齐导致的边缘错位，不是毛刺
            if (Math.Max(w, h) > 70 || Math.Min(w, h) > 40) continue;

            using var comp = new Mat(extra, new Rect(x, y, w, h));

            using var dt = new Mat();
            Cv2.DistanceTransform(comp, dt, DistanceTypes.L2, DistanceTransformMasks.Mask3);
            Cv2.MinMaxLoc(dt, out _, out double maxDt);
            double height = 2 * maxDt / totalScale;
            if (height < p.MinHeight || height > Canon) continue;

            // 框角回到原图坐标（先逆掉细化，再逆 90°，最后逆归一化）
            var corners = new[]
            {
                MapBack(invM, invRefine, x, y, bestK, bestMirror),
                MapBack(invM, invRefine, x + w, y, bestK, bestMirror),
                MapBack(invM, invRefine, x + w, y + h, bestK, bestMirror),
                MapBack(invM, invRefine, x, y + h, bestK, bestMirror),
            };
            double bx0 = double.MaxValue, by0 = double.MaxValue, bx1 = double.MinValue, by1 = double.MinValue;
            foreach (var c in corners)
            {
                bx0 = Math.Min(bx0, c.X); by0 = Math.Min(by0, c.Y);
                bx1 = Math.Max(bx1, c.X); by1 = Math.Max(by1, c.Y);
            }

            // 选了 ROI 就只认 ROI 里的毛刺
            if (p.Roi is Rect roi && !roi.Contains(new Point((int)Math.Round((bx0 + bx1) / 2), (int)Math.Round((by0 + by1) / 2))))
                continue;

            spots.Add(new BurrSpot(bx0, by0, Math.Max(1, bx1 - bx0), Math.Max(1, by1 - by0),
                Math.Round(height, 2), Math.Round(area / (totalScale * totalScale), 1)));

            // 这一块的轮廓点整条映射回原图，最后画红色轮廓
            using var compClone = comp.Clone();
            Cv2.FindContours(compClone, out var ccs, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var cc in ccs)
            {
                if (cc.Length < 3) continue;
                var mapped = new Point[cc.Length];
                for (int j = 0; j < cc.Length; j++)
                {
                    var pb = MapBack(invM, invRefine, x + cc[j].X, y + cc[j].Y, bestK, bestMirror);
                    mapped[j] = new Point(
                        Math.Clamp((int)Math.Round(pb.X), 0, current.Width - 1),
                        Math.Clamp((int)Math.Round(pb.Y), 0, current.Height - 1));
                }
                outlines.Add(mapped);
            }
        }

        spots.Sort((a, b) => b.Height.CompareTo(a.Height));

        using (var draw = ToBgr(current))
        {
            var red = new Scalar(48, 59, 255);
            var green = new Scalar(60, 180, 60);
            int th = Math.Max(2, (int)Math.Round(Math.Min(draw.Width, draw.Height) / 500.0));

            // 先把「检测范围」画出来：对正后的零件外轮廓（毛刺只在它附近找）
            using (var rmClone = rotMask.Clone())
            {
                Cv2.FindContours(rmClone, out var mc, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
                if (mc.Length > 0)
                {
                    var big = mc.OrderByDescending(c => c.Length).First();
                    var gp = new Point[big.Length];
                    for (int j = 0; j < big.Length; j++)
                    {
                        var pb = MapBack(invM, invRefine, big[j].X, big[j].Y, bestK, bestMirror);
                        gp[j] = new Point(
                            Math.Clamp((int)Math.Round(pb.X), 0, current.Width - 1),
                            Math.Clamp((int)Math.Round(pb.Y), 0, current.Height - 1));
                    }
                    Cv2.Polylines(draw, new[] { gp }, true, green, Math.Max(1, th - 1), LineTypes.AntiAlias);
                }
            }

            // 再画毛刺：红色轮廓
            foreach (var o in outlines)
                Cv2.Polylines(draw, new[] { o }, true, red, th, LineTypes.AntiAlias);

            if (spots.Count > 0)
            {
                var s0 = spots[0];
                Cv2.PutText(draw, "H" + s0.Height.ToString("F1"),
                    new Point(Math.Max(0, (int)Math.Round(s0.X)), Math.Max(16, (int)Math.Round(s0.Y) - 6)),
                    HersheyFonts.HersheyPlain, 1.0, red, Math.Max(1, th - 1), LineTypes.AntiAlias);
            }
            draw.CopyTo(outMat);
        }

        string note = spots.Count > 0
            ? $"检测范围=零件外轮廓附近；找到 {spots.Count} 处，最高 {spots[0].Height:F1}px"
            : "零件外轮廓附近没找到超过阈值的毛刺";
        return (spots, outMat, note);
    }

    /// <summary>把零件轮廓归一化到 512 画布（按面积缩放、按中心摆正），输出 mask 和「原图→画布」变换。</summary>
    private static bool NormalizePart(Mat gray, out Mat canonMask, out Mat m, out double scale)
    {
        canonMask = new Mat();
        m = new Mat();
        scale = 1;
        if (!PartMask(gray, out var mask, out var contour)) return false;

        double area = Cv2.CountNonZero(mask);
        if (area < 2000) return false;

        // 用「外接框」定尺度/中心，比用轮廓面积稳（零件有一部分边没判出来时面积会偏）
        var box = Cv2.BoundingRect(contour);
        if (box.Width < 40 || box.Height < 40) return false;
        scale = CanonPart / Math.Sqrt((double)box.Width * box.Height);
        var rect = Cv2.MinAreaRect(contour);
        var c = new Point2f(box.X + box.Width / 2f, box.Y + box.Height / 2f);

        // 先把零件转到「正的」再缩放：minAreaRect 的角度由长边给出，90° 的歧义后面用 4 方向兜底
        m = Cv2.GetRotationMatrix2D(c, rect.Angle, scale);
        m.At<double>(0, 2) += Canon / 2.0 - c.X;
        m.At<double>(1, 2) += Canon / 2.0 - c.Y;

        Cv2.WarpAffine(mask, canonMask, m, new Size(Canon, Canon),
            InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        return true;
    }

    /// <summary>找零件外轮廓并填成实心 mask。选外接框最大的轮廓（零件缺边时按轮廓面积会选错）。</summary>
    private static bool PartMask(Mat gray, out Mat mask, out Point[] contour)
    {
        mask = new Mat();
        contour = Array.Empty<Point>();

        using var blur = new Mat();
        Cv2.GaussianBlur(gray, blur, new Size(5, 5), 0);

        using var edges = new Mat();
        Cv2.Canny(blur, edges, 40, 120);

        using var k3 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Dilate(edges, edges, k3, iterations: 1);
        using var k15 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(15, 15));
        Cv2.MorphologyEx(edges, edges, MorphTypes.Close, k15);

        Cv2.FindContours(edges, out var contours, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxNone);
        if (contours.Length == 0) return false;

        double best = 0;
        Point[]? bestC = null;
        foreach (var c in contours)
        {
            if (c.Length < 5) continue;
            var r = Cv2.BoundingRect(c);
            double a = (double)r.Width * r.Height;
            if (a > best) { best = a; bestC = c; }
        }
        if (bestC == null || best < 4000) return false;

        contour = bestC;
        mask = Mat.Zeros(gray.Size(), MatType.CV_8UC1);
        Cv2.DrawContours(mask, new[] { bestC }, -1, Scalar.All(255), -1);
        return true;
    }

    /// <summary>顺时针转 k 个 90°（返回新图，调用方负责释放）。</summary>
    private static Mat Rotate90(Mat src, int k)
    {
        var cur = src.Clone();
        for (int i = 0; i < (k % 4 + 4) % 4; i++)
        {
            var next = new Mat();
            Cv2.Rotate(cur, next, RotateFlags.Rotate90Clockwise);
            cur.Dispose();
            cur = next;
        }
        return cur;
    }

    /// <summary>画布上的点 → 原图坐标（逆细化 → 逆 90° 旋转 → 逆归一化）。</summary>
    private static Point2f MapBack(Mat invM, Mat invRefine, double u, double v, int k, int mirror)
    {
        // 先逆掉姿态细化
        double rx = invRefine.At<double>(0, 0) * u + invRefine.At<double>(0, 1) * v + invRefine.At<double>(0, 2);
        double ry = invRefine.At<double>(1, 0) * u + invRefine.At<double>(1, 1) * v + invRefine.At<double>(1, 2);

        double x = rx, y = ry;
        for (int i = 0; i < (k % 4 + 4) % 4; i++)
        {
            // 顺时针的逆：逆时针 (x,y) -> (y, S-1-x)
            double nx = y;
            double ny = Canon - 1 - x;
            x = nx; y = ny;
        }
        if (mirror == 1) x = Canon - 1 - x;
        double ox = invM.At<double>(0, 0) * x + invM.At<double>(0, 1) * y + invM.At<double>(0, 2);
        double oy = invM.At<double>(1, 0) * x + invM.At<double>(1, 1) * y + invM.At<double>(1, 2);
        return new Point2f((float)ox, (float)oy);
    }

    private static void WriteLabel(Mat bgr, int count, double height)
    {
        string txt = count > 0 ? $"NG {count} ({height:F1}px)" : "OK";
        Cv2.PutText(bgr, txt, new Point(16, 40), HersheyFonts.HersheyDuplex, 1.1,
            count > 0 ? new Scalar(48, 59, 255) : new Scalar(60, 180, 60), 2, LineTypes.AntiAlias);
    }

    private static Mat ToBgr(Mat src)
    {
        var bgr = new Mat();
        if (src.Channels() == 3) src.CopyTo(bgr);
        else if (src.Channels() == 4) Cv2.CvtColor(src, bgr, ColorConversionCodes.BGRA2BGR);
        else Cv2.CvtColor(src, bgr, ColorConversionCodes.GRAY2BGR);
        return bgr;
    }

    private static Mat ToGray(Mat src)
    {
        var g = new Mat();
        if (src.Channels() == 1) src.CopyTo(g);
        else if (src.Channels() == 4) Cv2.CvtColor(src, g, ColorConversionCodes.BGRA2GRAY);
        else Cv2.CvtColor(src, g, ColorConversionCodes.BGR2GRAY);
        return g;
    }
}
