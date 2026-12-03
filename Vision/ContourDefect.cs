using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace NoCodeVision.Vision;

/// <summary>一处外轮廓偏差：外接框、近似面积、类型（缺失 / 凸出）和最大有符号距离(px)。</summary>
public sealed record ContourDefectSpot(double X, double Y, double W, double H, double Area, string Kind, Point[] Contour, double MaxDepth);

/// <summary>外轮廓比对参数。</summary>
public sealed class ContourDefectParam
{
    /// <summary>比这小的差异当噪点扔掉（像素²）。</summary>
    public double MinArea { get; set; } = 80;

    /// <summary>轮廓正常抖动留多少像素余量。</summary>
    public double Tolerance { get; set; } = 8;
}

/// <summary>
/// 轻量外轮廓缺失 / 凸出检测：把标准件轮廓对齐到当前件，然后在标准轮廓点上算到检测轮廓的
/// 有符号距离 d(s)（外正内负，单位就是像素，相当于标准图 − 检测图），按产品左右两半分别分段。
/// d &gt; 0 = 缺料/缺口，d &lt; 0 = 凸出/毛边；只看外形，免训练。
/// </summary>
public static class ContourDefectFinder
{
    public static (List<ContourDefectSpot> spots, Mat overlay, string note) Find(
        Mat current, Mat golden, ContourDefectParam p)
    {
        var spots = new List<ContourDefectSpot>();
        if (current == null || current.Empty() || golden == null || golden.Empty())
            return (spots, new Mat(), "没有图");

        using var curMask = new Mat();
        using var goldMask = new Mat();
        if (!PartMask(current, curMask, out var curContour))
            return (spots, ToBgr(current), "当前图没找到完整外轮廓");
        if (!PartMask(golden, goldMask, out var goldContour))
            return (spots, ToBgr(current), "标准图没找到完整外轮廓");

        if (goldMask.Size() != curMask.Size())
        {
            using var resized = new Mat();
            Cv2.Resize(goldMask, resized, curMask.Size(), 0, 0, InterpolationFlags.Area);
            resized.CopyTo(goldMask);
        }

        // 用最小外接矩形把标准件转到当前件同角度、同尺度，再小范围搜平移消掉定位残差
        var curRect = Cv2.MinAreaRect(curContour);
        var goldRect = Cv2.MinAreaRect(goldContour);
        double angle = curRect.Angle - goldRect.Angle;
        while (angle > 90) angle -= 180;
        while (angle < -90) angle += 180;
        // MinAreaRect 的角度按长边给，长边方向换了会差 90°，这里折算到 ±45° 内。
        if (angle > 45) angle -= 90;
        else if (angle < -45) angle += 90;
        double scale = Math.Clamp(
            Math.Sqrt(Cv2.ContourArea(curContour) / Math.Max(1.0, Cv2.ContourArea(goldContour))), 0.85, 1.15);
        var goldCenter = new Point2f((float)goldRect.Center.X, (float)goldRect.Center.Y);
        var curCenter = new Point2f((float)curRect.Center.X, (float)curRect.Center.Y);
        using var bestT = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
        long best = long.MaxValue;
        // MinAreaRect 的角度只作初值，再在 ±10° 内细搜；不然整条基准轮廓离位，算出来的 d(s) 全是假的。
        foreach (double a in new[] { angle - 10, angle, angle + 10 })
        {
            using var baseT = Cv2.GetRotationMatrix2D(goldCenter, a, scale);
            baseT.At<double>(0, 2) += curCenter.X - goldCenter.X;
            baseT.At<double>(1, 2) += curCenter.Y - goldCenter.Y;

            for (int dx = -8; dx <= 8; dx += 4)
            for (int dy = -8; dy <= 8; dy += 4)
            {
                using var t = baseT.Clone();
                t.At<double>(0, 2) += dx;
                t.At<double>(1, 2) += dy;
                using var cand = new Mat();
                Cv2.WarpAffine(goldMask, cand, t, curMask.Size(),
                    InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
                using var xr = new Mat();
                Cv2.BitwiseXor(curMask, cand, xr);
                long v = Cv2.CountNonZero(xr);
                if (v < best) { best = v; t.CopyTo(bestT); }
            }
        }

        using var aligned = new Mat();
        Cv2.WarpAffine(goldMask, aligned, bestT, curMask.Size(),
            InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));

        // 对齐后的标准轮廓（基准）和当前件轮廓
        Cv2.FindContours(aligned, out var alignedCs, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        Cv2.FindContours(curMask, out var curCs, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (alignedCs.Length == 0 || curCs.Length == 0)
            return (spots, ToBgr(current), "没找到完整外轮廓");
        var stdOutline = alignedCs.OrderByDescending(c => Cv2.ContourArea(c)).First();
        var curOutline = curCs.OrderByDescending(c => Cv2.ContourArea(c)).First();

        int tol = (int)Math.Clamp(Math.Round(p.Tolerance <= 0 ? 8 : p.Tolerance), 0, 20);
        double minArea = Math.Max(4, p.MinArea <= 0 ? 80 : p.MinArea);
        double maxArea = curMask.Width * curMask.Height * 0.02;
        double maxDepth = Math.Min(60, curMask.Width * 0.05); // 超过这个深度基本是对齐错位，不是缺陷
        spots.AddRange(SignedDistanceSegments(stdOutline, curOutline, tol, minArea, maxArea, maxDepth));

        var overlay = ToBgr(current);
        var red = new Scalar(0, 0, 255);
        foreach (var s in spots)
        {
            // 按缺陷的真实轮廓描红边，不用矩形框
            Cv2.DrawContours(overlay, new[] { s.Contour }, -1, red, 2);
            string label = (s.Kind == "凸出" ? "EXTRA " : "MISS ") + s.MaxDepth.ToString("F0") + "px";
            Cv2.PutText(overlay, label, new Point((int)s.X, Math.Max(16, (int)s.Y - 6)),
                HersheyFonts.HersheySimplex, 0.55, red, 1);
        }

        int extraN = spots.Count(s => s.Kind == "凸出");
        int missN = spots.Count(s => s.Kind == "缺失");
        double extraArea = spots.Where(s => s.Kind == "凸出").Sum(s => s.Area);
        double missArea = spots.Where(s => s.Kind == "缺失").Sum(s => s.Area);
        double extraMax = spots.Where(s => s.Kind == "凸出").Select(s => s.MaxDepth).DefaultIfEmpty(0).Max();
        double missMax = spots.Where(s => s.Kind == "缺失").Select(s => s.MaxDepth).DefaultIfEmpty(0).Max();
        string note = spots.Count == 0
            ? "外轮廓和标准件一致，没有缺失或凸出"
            : $"凸出 {extraN} 段、最深 {extraMax:F0}px、约 {extraArea:F0}px²；缺失 {missN} 段、最深 {missMax:F0}px、约 {missArea:F0}px²；红色轮廓=缺陷，文字=深度(px)";
        return (spots, overlay, note);
    }

    /// <summary>
    /// 在基准（标准）轮廓点上算到检测轮廓的有符号距离：外正内负，单位就是像素。
    /// 按工件包围盒中线分成左右两半，跨半边不合并成同一段。
    /// </summary>
    private static List<ContourDefectSpot> SignedDistanceSegments(
        Point[] standard, Point[] detected, int tol, double minArea, double maxArea, double maxDepth)
    {
        var result = new List<ContourDefectSpot>();
        var std = Cv2.ApproxPolyDP(standard, 1.5, true);
        var cur = Cv2.ApproxPolyDP(detected, 1.5, true);
        if (std.Length < 3 || cur.Length < 3) return result;

        var box = Cv2.BoundingRect(std);
        double midX = box.X + box.Width / 2.0;

        var run = new List<Point>();
        var distances = new List<double>();
        string? runKind = null;
        int runHalf = -1;

        void Flush()
        {
            if (run.Count == 0) return;
            double maxD = distances.Max(d => Math.Abs(d));
            double meanD = distances.Average(d => Math.Abs(d));
            double length = 0;
            for (int i = 1; i < run.Count; i++)
            {
                double dx = run[i].X - run[i - 1].X, dy = run[i].Y - run[i - 1].Y;
                length += Math.Sqrt(dx * dx + dy * dy);
            }
            double area = length * meanD;   // 段长 × 平均深度 ≈ 缺陷面积(px²)
            if (area >= minArea && area <= maxArea && maxD > tol && maxD <= maxDepth)
            {
                var r = Cv2.BoundingRect(run.ToArray());
                if (r.Width >= 1 && r.Height >= 1)
                    result.Add(new ContourDefectSpot(r.X, r.Y, r.Width, r.Height,
                        area, runKind!, run.ToArray(), maxD));
            }
            run.Clear(); distances.Clear(); runKind = null; runHalf = -1;
        }

        foreach (var p in std)
        {
            // OpenCV 的 PointPolygonTest：正=轮廓内、负=轮廓外；取负号变成用户要的「外正内负」。
            // 返回值本身就是像素，不需要再换算。
            double d = -Cv2.PointPolygonTest(cur, p, true);
            int half = p.X <= midX ? 0 : 1;

            if (Math.Abs(d) <= tol)
            {
                Flush();
                continue;
            }

            string kind = d > 0 ? "缺失" : "凸出";   // 基准点在检测轮廓外 → 检测件少料
            if (run.Count > 0 && (runKind != kind || runHalf != half)) Flush();
            runKind = kind; runHalf = half;
            run.Add(p); distances.Add(d);
        }
        Flush();
        return result;
    }

    /// <summary>按背景亮度抠出深色工件，只留最大外轮廓；内孔、反光、背景横线都不参与。</summary>
    private static bool PartMask(Mat img, Mat mask, out Point[] contour)
    {
        contour = Array.Empty<Point>();
        using var gray = new Mat();
        if (img.Channels() == 3) Cv2.CvtColor(img, gray, ColorConversionCodes.BGR2GRAY);
        else img.CopyTo(gray);

        // 每张图曝光都不一样，固定阈值或逐图 Otsu 都会把边缘切得不一样；
        // 用画面四周的背景亮度定一个相对阈值，深浅变化不影响外轮廓。
        var bgSamples = new List<byte>();
        for (int x = 0; x < gray.Width; x += 16)
        {
            bgSamples.Add(gray.At<byte>(0, x));
            bgSamples.Add(gray.At<byte>(gray.Height - 1, x));
        }
        for (int y = 0; y < gray.Height; y += 16)
        {
            bgSamples.Add(gray.At<byte>(y, 0));
            bgSamples.Add(gray.At<byte>(y, gray.Width - 1));
        }
        bgSamples.Sort();
        double bg = bgSamples[bgSamples.Count / 2];
        int th = (int)Math.Clamp(Math.Round(bg * 0.65), 40, 220);
        Cv2.Threshold(gray, mask, th, 255, ThresholdTypes.BinaryInv);

        Cv2.FindContours(mask, out var contours, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0) return false;
        var best = contours.OrderByDescending(c => Cv2.ContourArea(c)).First();
        if (Cv2.ContourArea(best) < 100) return false;
        contour = best;

        mask.SetTo(Scalar.All(0));
        Cv2.DrawContours(mask, new[] { best }, -1, Scalar.All(255), -1);
        return true;
    }

    private static Mat ToBgr(Mat img)
    {
        var dst = new Mat();
        if (img.Channels() == 3) img.CopyTo(dst);
        else Cv2.CvtColor(img, dst, ColorConversionCodes.GRAY2BGR);
        return dst;
    }
}
