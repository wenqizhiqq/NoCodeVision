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

    /// <summary>
    /// 只看圈住的那块（手绘不规则轮廓）。和 ROI 小图同尺寸，非 0 的地方才算数；
    /// null = 不限制。
    /// </summary>
    public Mat? Mask { get; set; }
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
                for (int i = 0; i < spots.Count && i < 10; i++)
                {
                    var s = spots[i];
                    Cv2.PutText(draw, $"BURR H{s.Height:F1}px",
                        new Point(Math.Max(0, (int)Math.Round(s.X)), Math.Max(18, (int)Math.Round(s.Y) - 8)),
                        HersheyFonts.HersheyPlain, 1.1, red, Math.Max(1, th - 1), LineTypes.AntiAlias);
                }
            }
            draw.CopyTo(outMat);
        }

        string note = spots.Count > 0
            ? $"检测范围=零件外轮廓附近；找到 {spots.Count} 处，最高 {spots[0].Height:F1}px"
            : "零件外轮廓附近没找到超过阈值的毛刺";
        return (spots, outMat, note);
    }

    /// <summary>
    /// ROI 内对齐后直接比对：current 是「画ROI(跟随定位)」校正出来的小图，golden 是同区域的标准小图。
    /// 两张图已经同尺度、同朝向，只需再搜一点点平移/缩放/旋转消掉定位残差；
    /// 当前件比标准多出来的那一小块就是毛刺。结果画在原图 source 上：
    /// 红色不规则轮廓 + 毛刺上方文字 + 右上角放大窗（毛刺只有几个像素，不放大看不清）。
    /// </summary>
    public static (List<BurrSpot> spots, Mat overlay, string note) FindAligned(
        Mat source, Mat current, Mat golden, BurrParam p, Mat patchToSource)
    {
        var spots = new List<BurrSpot>();
        if (source == null || source.Empty())
            return (spots, new Mat(), "没有原图");
        if (current == null || current.Empty() || golden == null || golden.Empty()
            || patchToSource == null || patchToSource.Empty())
            return (spots, ToBgr(source), "没有 ROI 小图或标准小图");

        using var curGray = ToGray(current);
        using var goldGray0 = ToGray(golden);
        using var goldGray = new Mat();
        if (goldGray0.Size() != curGray.Size())
            Cv2.Resize(goldGray0, goldGray, curGray.Size(), 0, 0, InterpolationFlags.Area);
        else
            goldGray0.CopyTo(goldGray);

        if (!PartMaskSmall(curGray, out var curMask))
            return (spots, ToBgr(source), "ROI 里没看到工件边缘（框大一点或换个位置）");
        if (!PartMaskSmall(goldGray, out var goldMask))
            return (spots, ToBgr(source), "标准小图里没看到工件边缘");

        // 定位残差：模板匹配在小图上还会差十几像素，先粗搜平移/缩放/旋转，
        // 再在最优附近细搜，取和标准轮廓 XOR 最小的摆放（对齐后误差只剩形状差异）。
        var bestT = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
        bestT.Set(0, 0, 1.0);
        bestT.Set(1, 1, 1.0);
        long bestScore = long.MaxValue;
        double bAng = 0, bSc = 1, bDx = 0, bDy = 0;
        var center = new Point2f(curGray.Width / 2f, curGray.Height / 2f);

        void TryPose(double ang, double sc, double dx, double dy)
        {
            using var t = Cv2.GetRotationMatrix2D(center, ang, sc);
            t.At<double>(0, 2) += dx;
            t.At<double>(1, 2) += dy;
            using var cand = new Mat();
            Cv2.WarpAffine(goldMask, cand, t, curGray.Size(),
                InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
            using var xr = new Mat();
            Cv2.BitwiseXor(curMask, cand, xr);
            long v = Cv2.CountNonZero(xr);
            if (v < bestScore)
            {
                bestScore = v;
                bAng = ang; bSc = sc; bDx = dx; bDy = dy;
                t.CopyTo(bestT);
            }
        }

        foreach (double ang in new[] { -10.0, -6.0, -3.0, 0.0, 3.0, 6.0, 10.0 })
        foreach (double sc in new[] { 0.95, 1.0, 1.05 })
        foreach (double dx in new[] { -30.0, -18.0, -6.0, 6.0, 18.0, 30.0 })
        foreach (double dy in new[] { -30.0, -18.0, -6.0, 6.0, 18.0, 30.0 })
            TryPose(ang, sc, dx, dy);

        for (double ang = bAng - 3; ang <= bAng + 3; ang += 1)
        for (double sc = bSc - 0.05; sc <= bSc + 0.05; sc += 0.025)
        for (double dx = bDx - 5; dx <= bDx + 5; dx += 2.5)
        for (double dy = bDy - 5; dy <= bDy + 5; dy += 2.5)
            TryPose(ang, sc, dx, dy);

        using var alignedGold = new Mat();
        Cv2.WarpAffine(goldMask, alignedGold, bestT, curGray.Size(),
            InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));

        // 逐行/逐列量轮廓：当前件比标准「多鼓出来」的那一段就是毛刺。
        // 只量凸台右边那条竖直边（工件整体平移几个像素不会误报）：
        // 轮廓由逐行的真实边界点连成折线，所以画出来是不规则形状。
        var patchOutlines = new List<(Point[] pts, double cx, double cy)>();
        var patchSpots = new List<(double X, double Y, double W, double H, double Height, double Area)>();
        int pw = curGray.Width, ph = curGray.Height;
        int tol = Math.Max(1, (int)Math.Round(Math.Clamp(p.Tolerance, 0, 10)));

        var curMaxX = Enumerable.Repeat(-1, ph).ToArray();
        var goldMaxX = Enumerable.Repeat(-1, ph).ToArray();

        for (int y = 0; y < ph; y++)
        {
            for (int x = 0; x < pw; x++)
            {
                if (curMask.At<byte>(y, x) != 0) curMaxX[y] = x;
                if (alignedGold.At<byte>(y, x) != 0) goldMaxX[y] = x;
            }
        }

        // 只看标准小图里「最右边那条竖直边」（凸台的右边）：
        // 标准件上这条边基本是直的，当前件某几行多鼓出去（或凹进去）超过容差，就是毛刺/缺口。
        int maxGx = goldMaxX.Max();
        int bandStart = -1, bandEnd = -1, bestLen = 0, runStart = -1;
        for (int y = 0; y <= ph; y++)
        {
            bool inBand = y < ph && goldMaxX[y] >= 0 && goldMaxX[y] >= maxGx - 2;
            if (inBand)
            {
                if (runStart < 0) runStart = y;
            }
            else if (runStart >= 0)
            {
                if (y - runStart > bestLen) { bestLen = y - runStart; bandStart = runStart; bandEnd = y; }
                runStart = -1;
            }
        }
        if (bandStart >= 0 && bandEnd - bandStart >= 6)
        {
            // 整体左右偏移（定位残差）：取这一段差值的中间值
            var diffs = new List<int>();
            for (int y = bandStart; y < bandEnd; y++)
                if (curMaxX[y] >= 0 && goldMaxX[y] >= 0) diffs.Add(curMaxX[y] - goldMaxX[y]);
            diffs.Sort();
            int shift = diffs.Count > 0 ? diffs[diffs.Count / 2] : 0;

            // mode 0 = 鼓出去（毛刺） 1 = 凹进去（缺口）
            // 只认 1~12 像素的局部变化：差得太多的是凸台整体错开/边缘没对上，不是毛刺。
            const int maxBurr = 12;
            for (int mode = 0; mode < 2; mode++)
            {
                int start = -1, bestD = 0;
                var edge = new List<Point>();
                for (int y = bandStart; y <= bandEnd; y++)
                {
                    int d = (y < bandEnd && curMaxX[y] >= 0 && goldMaxX[y] >= 0)
                        ? curMaxX[y] - goldMaxX[y] - shift : 0;
                    bool hit = mode == 0 ? (d > tol && d <= maxBurr) : (d < -tol && d >= -maxBurr);
                    if (hit)
                    {
                        if (start < 0) { start = y; bestD = 0; edge = new List<Point>(); }
                        bestD = Math.Max(bestD, Math.Abs(d));
                        edge.Add(new Point(curMaxX[y], y));
                    }
                    else if (start >= 0)
                    {
                        int len = y - start;
                        if (len >= 2 && len <= 16 && bestD >= p.MinHeight && bestD * len >= p.MinArea)
                        {
                            int gx = goldMaxX[start] + shift;
                            var poly = new List<Point> { new(gx, start) };
                            poly.AddRange(edge);
                            poly.Add(new Point(goldMaxX[y - 1] + shift, y - 1));
                            int x0 = edge.Min(q => q.X), x1 = edge.Max(q => q.X);
                            patchOutlines.Add((poly.ToArray(), (x0 + x1) / 2.0, (start + y - 1) / 2.0));
                            patchSpots.Add((x0, start, Math.Max(1, x1 - x0), len, bestD, bestD * len));
                        }
                        start = -1;
                    }
                }
            }
        }

        // 手绘轮廓：只保留圈住区域里的毛刺（mask 中心点判定）；轮廓也一起同步过滤
        bool useMask = p.Mask != null && !p.Mask.Empty() && p.Mask.Size() == curGray.Size();
        if (useMask && patchSpots.Count > 0)
        {
            var mask = p.Mask!;
            var keepS = new List<(double X, double Y, double W, double H, double Height, double Area)>();
            var keepO = new List<(Point[] pts, double cx, double cy)>();
            for (int i = 0; i < patchSpots.Count; i++)
            {
                var s = patchSpots[i];
                int mx = Math.Clamp((int)Math.Round(s.X + s.W / 2), 0, curGray.Width - 1);
                int my = Math.Clamp((int)Math.Round(s.Y + s.H / 2), 0, curGray.Height - 1);
                if (mask.At<byte>(my, mx) == 0) continue;
                keepS.Add(s);
                if (i < patchOutlines.Count) keepO.Add(patchOutlines[i]);
            }
            patchSpots = keepS;
            patchOutlines = keepO;
        }

        // 小图坐标 → 原图坐标；毛刺框和轮廓都给原图坐标，后面的「显示结果」也能直接画
        var draw = ToBgr(source);
        var red = new Scalar(48, 59, 255);
        var green = new Scalar(60, 180, 60);
        int th = Math.Max(2, (int)Math.Round(Math.Min(draw.Width, draw.Height) / 480.0));

        var mappedOutlines = new List<Point[]>();
        foreach (var (pts, _, _) in patchOutlines)
        {
            var mp = new Point[pts.Length];
            for (int j = 0; j < pts.Length; j++)
            {
                var q = MapPt(patchToSource, pts[j].X, pts[j].Y);
                mp[j] = new Point(
                    Math.Clamp((int)Math.Round(q.X), 0, draw.Width - 1),
                    Math.Clamp((int)Math.Round(q.Y), 0, draw.Height - 1));
            }
            mappedOutlines.Add(mp);
        }

        var resultSpots = new List<BurrSpot>();
        foreach (var (x, y, w, h, height, area) in patchSpots)
        {
            var c0 = MapPt(patchToSource, x, y);
            var c1 = MapPt(patchToSource, x + w, y + h);
            double bx0 = Math.Min(c0.X, c1.X), by0 = Math.Min(c0.Y, c1.Y);
            double bx1 = Math.Max(c0.X, c1.X), by1 = Math.Max(c0.Y, c1.Y);
            resultSpots.Add(new BurrSpot(bx0, by0, Math.Max(1, bx1 - bx0), Math.Max(1, by1 - by0),
                height, area));
        }
        resultSpots.Sort((a, b) => b.Height.CompareTo(a.Height));

        // 检测范围画绿框：手绘就照着不规则轮廓画，矩形就画 ROI 四角
        if (useMask)
        {
            using var mkClone = p.Mask!.Clone();
            Cv2.FindContours(mkClone, out var maskContours, out _,
                RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var mc in maskContours)
            {
                if (mc.Length < 3) continue;
                var gp = new Point[mc.Length];
                for (int j = 0; j < mc.Length; j++)
                {
                    var q = MapPt(patchToSource, mc[j].X, mc[j].Y);
                    gp[j] = new Point(
                        Math.Clamp((int)Math.Round(q.X), 0, draw.Width - 1),
                        Math.Clamp((int)Math.Round(q.Y), 0, draw.Height - 1));
                }
                Cv2.Polylines(draw, new[] { gp }, true, green, Math.Max(1, th - 1), LineTypes.AntiAlias);
            }
        }
        else
        {
            var roiQuad = new[]
            {
                MapPt(patchToSource, 0, 0),
                MapPt(patchToSource, curGray.Width, 0),
                MapPt(patchToSource, curGray.Width, curGray.Height),
                MapPt(patchToSource, 0, curGray.Height),
            };
            Cv2.Polylines(draw, new[]
            {
                roiQuad.Select(q => new Point(
                    Math.Clamp((int)Math.Round(q.X), 0, draw.Width - 1),
                    Math.Clamp((int)Math.Round(q.Y), 0, draw.Height - 1))).ToArray()
            }, true, green, Math.Max(1, th - 1), LineTypes.AntiAlias);
        }

        // 毛刺：不规则红色轮廓
        foreach (var o in mappedOutlines)
            Cv2.Polylines(draw, new[] { o }, true, red, th, LineTypes.AntiAlias);

        // 毛刺上方写文字
        foreach (var s in resultSpots)
        {
            int tx = Math.Max(0, (int)Math.Round(s.X));
            int ty = (int)Math.Round(s.Y) - 6;
            if (ty < 16) ty = (int)Math.Round(s.Y + s.H) + 16;
            Cv2.PutText(draw, $"BURR H{s.Height:F1}px", new Point(tx, ty),
                HersheyFonts.HersheyPlain, 0.7, red, Math.Max(1, th - 1), LineTypes.AntiAlias);
        }

        // 右上角放大窗：毛刺只有几个像素，放大 4~6 倍才看得清
        int inset = Math.Clamp(draw.Width / 4, 140, 220);
        for (int i = 0; i < resultSpots.Count && i < 3; i++)
        {
            var s = resultSpots[i];
            double ccx = s.X + s.W / 2, ccy = s.Y + s.H / 2;
            int half = 30;
            int rx = (int)Math.Round(ccx) - half;
            int ry = (int)Math.Round(ccy) - half;
            int rw2 = half * 2, rh2 = half * 2;
            if (rx < 0) { rw2 += rx; rx = 0; }
            if (ry < 0) { rh2 += ry; ry = 0; }
            if (rx + rw2 > draw.Width) rw2 = draw.Width - rx;
            if (ry + rh2 > draw.Height) rh2 = draw.Height - ry;
            if (rw2 < 8 || rh2 < 8) continue;

            using var crop = new Mat(draw, new Rect(rx, ry, rw2, rh2));
            using var mag = new Mat();
            Cv2.Resize(crop, mag, new Size(inset, inset), 0, 0, InterpolationFlags.Nearest);

            double kx = (double)inset / rw2, ky = (double)inset / rh2;
            foreach (var o in mappedOutlines)
            {
                var mp = o.Select(p => new Point(
                    Math.Clamp((int)Math.Round((p.X - rx) * kx), 0, inset - 1),
                    Math.Clamp((int)Math.Round((p.Y - ry) * ky), 0, inset - 1))).ToArray();
                Cv2.Polylines(mag, new[] { mp }, true, red, 2, LineTypes.AntiAlias);
            }

            int ix = draw.Width - inset - 12;
            int iy = 12 + i * (inset + 30);
            using var roi = new Mat(draw, new Rect(ix, iy, inset, inset));
            mag.CopyTo(roi);
            Cv2.Rectangle(draw, new Rect(ix - 1, iy - 1, inset + 2, inset + 2), green, 1);
            Cv2.PutText(draw, $"BURR H{s.Height:F1}px", new Point(ix, Math.Max(11, iy - 5)),
                HersheyFonts.HersheyPlain, 0.7, red, 1, LineTypes.AntiAlias);
        }

        string note = resultSpots.Count > 0
            ? $"ROI 内和标准小图比：找到 {resultSpots.Count} 处，最高 {resultSpots[0].Height:F1}px"
            : "ROI 内和标准小图一致，没找到毛刺";
        return (resultSpots, draw, note);
    }

    /// <summary>小 ROI 里找工件实心 mask（Canny 找边 → 闭运算 → 填最大轮廓）。</summary>
    private static bool PartMaskSmall(Mat gray, out Mat mask)
    {
        mask = new Mat();
        using var blur = new Mat();
        Cv2.GaussianBlur(gray, blur, new Size(3, 3), 0);

        using var edges = new Mat();
        Cv2.Canny(blur, edges, 40, 120);

        using var k2 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2, 2));
        Cv2.Dilate(edges, edges, k2, iterations: 1);
        using var k5 = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        Cv2.MorphologyEx(edges, edges, MorphTypes.Close, k5);

        Cv2.FindContours(edges, out var contours, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxNone);
        Point[]? bestC = null;
        double bestA = 0;
        foreach (var c in contours)
        {
            if (c.Length < 5) continue;
            double a = Cv2.ContourArea(c);
            if (a > bestA) { bestA = a; bestC = c; }
        }
        if (bestC == null || bestA < 40) return false;

        mask = Mat.Zeros(gray.Size(), MatType.CV_8UC1);
        Cv2.DrawContours(mask, new[] { bestC }, -1, Scalar.All(255), -1);
        return true;
    }

    /// <summary>2x3 仿射变换一个点。</summary>
    private static Point2f MapPt(Mat m, double x, double y)
        => new(
            (float)(m.At<double>(0, 0) * x + m.At<double>(0, 1) * y + m.At<double>(0, 2)),
            (float)(m.At<double>(1, 0) * x + m.At<double>(1, 1) * y + m.At<double>(1, 2)));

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
