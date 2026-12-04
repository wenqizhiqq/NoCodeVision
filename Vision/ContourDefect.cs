using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace NoCodeVision.Vision;

/// <summary>一处外轮廓偏差：外接框、面积和类型（缺失 / 凸出）。</summary>
public sealed record ContourDefectSpot(double X, double Y, double W, double H, double Area, string Kind, Point[] Contour);

/// <summary>外轮廓比对参数。</summary>
public sealed class ContourDefectParam
{
    /// <summary>比这小的差异当噪点扔掉（像素²）。</summary>
    public double MinArea { get; set; } = 80;

    /// <summary>轮廓正常抖动留多少像素余量。</summary>
    public double Tolerance { get; set; } = 3;
}

/// <summary>
/// 轻量外轮廓缺失 / 凸出检测：先用模板匹配把标准件对齐到当前件，再做标准图 − 检测图的轮廓差值。
/// 红轮廓只圈真正多料/缺料的区域：EXTRA = 凸出，MISS = 缺失；文字标面积(px²)。
/// 只看外形，免训练、不受内部纹理和光照影响。
/// </summary>
public static class ContourDefectFinder
{
    public static (List<ContourDefectSpot> spots, Mat overlay, string note) Find(
        Mat current, Mat golden, ContourDefectParam p)
    {
        var spots = new List<ContourDefectSpot>();
        if (current == null || current.Empty() || golden == null || golden.Empty())
            return (spots, new Mat(), "没有图");

        using var gold = new Mat();
        if (golden.Size() != current.Size())
            Cv2.Resize(golden, gold, current.Size(), 0, 0, InterpolationFlags.Area);
        else golden.CopyTo(gold);

        using var curMask = new Mat();
        using var goldMask = new Mat();
        if (!PartMask(current, curMask, out var curContour))
            return (spots, ToBgr(current), "当前图没找到完整外轮廓");
        if (!PartMask(gold, goldMask, out var goldContour))
            return (spots, ToBgr(current), "标准图没找到完整外轮廓");

        // 模板匹配：拿标准件外接框里的图像当模板，在当前图里找它的位置
        using var goldGray = new Mat();
        using var curGray = new Mat();
        Cv2.CvtColor(gold, goldGray, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(current, curGray, ColorConversionCodes.BGR2GRAY);

        var gb = Cv2.BoundingRect(goldContour);
        int margin = Math.Max(8, Math.Min(gb.Width, gb.Height) / 20);
        int x0 = Math.Max(0, gb.X - margin), y0 = Math.Max(0, gb.Y - margin);
        int x1 = Math.Min(gold.Width, gb.X + gb.Width + margin);
        int y1 = Math.Min(gold.Height, gb.Y + gb.Height + margin);
        var crop = new Rect(x0, y0, x1 - x0, y1 - y0);
        using var tpl = new Mat(goldGray, crop);
        using var match = new Mat();
        Cv2.MatchTemplate(curGray, tpl, match, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(match, out _, out double score, out _, out var maxLoc);
        if (score < 0.25)
            return (spots, ToBgr(current), $"模板匹配失败({score:F2})，检查标准图/拍摄角度");

        double dx = maxLoc.X - crop.X;
        double dy = maxLoc.Y - crop.Y;
        using var t = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
        t.At<double>(0, 0) = 1; t.At<double>(1, 1) = 1;
        t.At<double>(0, 2) = dx; t.At<double>(1, 2) = dy;

        using var aligned = new Mat();
        Cv2.WarpAffine(goldMask, aligned, t, curMask.Size(),
            InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));

        // 标准图 − 检测图：当前多出来的 = 凸出；标准多出来的 = 缺失
        using var invGold = new Mat();
        Cv2.BitwiseNot(aligned, invGold);
        using var extra = new Mat();
        Cv2.BitwiseAnd(curMask, invGold, extra);
        using var invCur = new Mat();
        Cv2.BitwiseNot(curMask, invCur);
        using var missing = new Mat();
        Cv2.BitwiseAnd(aligned, invCur, missing);

        int tol = (int)Math.Clamp(Math.Round(p.Tolerance <= 0 ? 3 : p.Tolerance), 0, 12);
        if (tol > 0)
        {
            int k = tol * 2 + 1;
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(k, k));
            Cv2.MorphologyEx(extra, extra, MorphTypes.Open, kernel);
            Cv2.MorphologyEx(missing, missing, MorphTypes.Open, kernel);
        }

        double minArea = Math.Max(4, p.MinArea <= 0 ? 80 : p.MinArea);
        double maxArea = curMask.Width * curMask.Height * 0.05;
        Collect(extra, "凸出", minArea, maxArea, spots);
        Collect(missing, "缺失", minArea, maxArea, spots);

        var overlay = ToBgr(current);
        var red = new Scalar(0, 0, 255);
        foreach (var s in spots)
        {
            Cv2.DrawContours(overlay, new[] { s.Contour }, -1, red, 2);
            string label = (s.Kind == "凸出" ? "EXTRA " : "MISS ") + s.Area.ToString("F0") + "px2";
            Cv2.PutText(overlay, label, new Point((int)s.X, Math.Max(16, (int)s.Y - 6)),
                HersheyFonts.HersheySimplex, 0.55, red, 1);
        }

        int extraN = spots.Count(s => s.Kind == "凸出");
        int missN = spots.Count(s => s.Kind == "缺失");
        double extraArea = spots.Where(s => s.Kind == "凸出").Sum(s => s.Area);
        double missArea = spots.Where(s => s.Kind == "缺失").Sum(s => s.Area);
        string note = spots.Count == 0
            ? "外轮廓和标准件一致，没有缺失或凸出"
            : $"凸出 {extraN} 处共 {extraArea:F0}px²、缺失 {missN} 处共 {missArea:F0}px²；红色轮廓=缺陷，文字=面积";
        return (spots, overlay, note);
    }

    private static void Collect(Mat diff, string kind, double minArea, double maxArea, List<ContourDefectSpot> spots)
    {
        Cv2.FindContours(diff, out var contours, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var c in contours)
        {
            double area = Cv2.ContourArea(c);
            if (area < minArea || area > maxArea) continue;
            var r = Cv2.BoundingRect(c);
            if (r.Width < 1 || r.Height < 1) continue;
            spots.Add(new ContourDefectSpot(r.X, r.Y, r.Width, r.Height, area, kind, c));
        }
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
