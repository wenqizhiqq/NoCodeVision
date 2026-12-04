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

    /// <summary>两张件允许的正常位置/边缘抖动，也是去噪开运算的核大小（px）。</summary>
    public double Tolerance { get; set; } = 5;

    /// <summary>ROI 内灰度差超过多少算缺陷（0~255）。浅色凸起跟背景只差二十来级灰度，调小才抓得到。</summary>
    public double GrayThreshold { get; set; } = 25;

    /// <summary>手动框的感兴趣区域（当前图像素坐标）；宽高 <=2 表示整图。</summary>
    public double RoiX, RoiY, RoiW, RoiH;
}

/// <summary>
/// 轻量外轮廓缺失 / 凸出检测：先用工件外轮廓质心把标准件对齐到当前件（含小幅旋转），
/// 再沿外轮廓一带做「标准图 − 检测图」的灰度差，差出来的连通块就是多料 / 缺料。
/// 红轮廓只圈真正多料/缺料区域：EXTRA = 凸出，MISS = 缺失；文字标面积(px²)。
/// 之所以不直接比二值轮廓：浅色胶带 / 浅色凸起跟背景亮度相近，抠轮廓时会被当成背景漏掉，只有灰度差才看得见。
/// 之所以只看轮廓一带：工件内部的花纹、丝印、内孔亮边每件都会晃，全图差分全是假点。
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
        if (!PartMask(current, curMask, out _))
            return (spots, ToBgr(current), "当前图没找到完整外轮廓");
        if (!PartMask(gold, goldMask, out _))
            return (spots, ToBgr(current), "标准图没找到完整外轮廓");

        // 对齐：只拿两张件的外轮廓质心去对（含小幅旋转），不用灰度模板，免得被背景明暗和丝印带偏。
        using var bestT = AlignByContour(goldMask, curMask);

        using var goldGray = new Mat();
        using var curGray = new Mat();
        Cv2.CvtColor(gold, goldGray, ColorConversionCodes.BGR2GRAY);
        Cv2.CvtColor(current, curGray, ColorConversionCodes.BGR2GRAY);

        using var alignedGray = new Mat();
        Cv2.WarpAffine(goldGray, alignedGray, bestT, curMask.Size(),
            InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
        using var alignedMask = new Mat();
        Cv2.WarpAffine(goldMask, alignedMask, bestT, curMask.Size(),
            InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
        // 旋转/平移后超出画面的那块是黑的，差分会变成一片假缺陷，这里记下哪些像素真的有效
        using var validFull = new Mat();
        using (var ones = new Mat(gold.Size(), MatType.CV_8UC1, Scalar.All(255)))
            Cv2.WarpAffine(ones, validFull, bestT, curMask.Size(),
                InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));

        int tol = (int)Math.Clamp(Math.Round(p.Tolerance <= 0 ? 5 : p.Tolerance), 1, 12);
        int openK = Math.Clamp(tol % 2 == 1 ? tol : tol + 1, 3, 9);   // 开运算核：抹掉边缘对不齐产生的细亮边
        double minArea = Math.Max(4, p.MinArea <= 0 ? 80 : p.MinArea);
        double grayTh = Math.Clamp(p.GrayThreshold <= 0 ? 25 : p.GrayThreshold, 3, 255);

        bool hasRoi = p.RoiW > 2 && p.RoiH > 2;
        var imgRect = new Rect(0, 0, current.Width, current.Height);
        Rect roi;
        if (hasRoi)
        {
            roi = new Rect((int)Math.Round(p.RoiX), (int)Math.Round(p.RoiY),
                (int)Math.Round(p.RoiW), (int)Math.Round(p.RoiH)).Intersect(imgRect);
        }
        else
        {
            // 没框 ROI 就只看工件附近：外接框往外放 40px，既有余量又不至于把整片背景的明暗差算进来
            using var union = new Mat();
            Cv2.BitwiseOr(curMask, alignedMask, union);
            var bb = Cv2.BoundingRect(union);
            roi = new Rect(bb.X - 40, bb.Y - 40, bb.Width + 80, bb.Height + 80).Intersect(imgRect);
        }

        if (roi.Width >= 8 && roi.Height >= 8)
        {
            using var unionMask = new Mat();
            Cv2.BitwiseOr(curMask, alignedMask, unionMask);
            // 只比外轮廓一带：工件内部的花纹、丝印、内孔亮边本来就会晃，全图差分全是假点。
            // 一带宽度给足，浅色凸起往外长出二十来像素也能整个圈住。
            int bandR = Math.Clamp(tol * 4, 12, 40);
            using var band = BandMask(unionMask, bandR);
            RoiDiff(curGray, alignedGray, curMask, alignedMask, validFull, band, roi,
                grayTh, openK, minArea, spots);
        }

        if (spots.Count == 0 && roi.Width >= 8 && roi.Height >= 8)
        {
            // 灰度差没找到时，再兜一层二值轮廓差：深色件上缺料/多料但颜色差很小的情形。
            // 只在这个范围内看，框了 ROI 就不该报框外的点。
            using var invGold = new Mat();
            Cv2.BitwiseNot(alignedMask, invGold);
            using var extra = new Mat();
            Cv2.BitwiseAnd(curMask, invGold, extra);
            using var invCur = new Mat();
            Cv2.BitwiseNot(curMask, invCur);
            using var missing = new Mat();
            Cv2.BitwiseAnd(alignedMask, invCur, missing);
            using var extraRoi = new Mat(extra, roi);
            using var missingRoi = new Mat(missing, roi);
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(openK, openK));
            Cv2.MorphologyEx(extraRoi, extraRoi, MorphTypes.Open, kernel);
            Cv2.MorphologyEx(missingRoi, missingRoi, MorphTypes.Open, kernel);
            double maxArea = roi.Width * roi.Height * 0.5;
            Collect(extraRoi, "凸出", minArea, maxArea, roi.X, roi.Y, spots);
            Collect(missingRoi, "缺失", minArea, maxArea, roi.X, roi.Y, spots);
        }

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

    /// <summary>
    /// 外轮廓对齐：质心对中 → 1/4 分辨率上粗搜旋转(±4°)和平移 → 全分辨率细化平移。
    /// 只匹配二值外形，所以背景明暗、丝印文字都带不偏。
    /// </summary>
    private static Mat AlignByContour(Mat goldMask, Mat curMask)
    {
        const int sc = 4;
        using var gS = new Mat();
        using var cS = new Mat();
        Cv2.Resize(goldMask, gS, new Size(Math.Max(8, goldMask.Width / sc), Math.Max(8, goldMask.Height / sc)),
            0, 0, InterpolationFlags.Nearest);
        Cv2.Resize(curMask, cS, gS.Size(), 0, 0, InterpolationFlags.Nearest);

        var gm = Cv2.Moments(gS);
        var cm = Cv2.Moments(cS);
        double gcx = gm.M00 > 0 ? gm.M10 / gm.M00 : gS.Width * 0.5;
        double gcy = gm.M00 > 0 ? gm.M01 / gm.M00 : gS.Height * 0.5;
        double ccx = cm.M00 > 0 ? cm.M10 / cm.M00 : cS.Width * 0.5;
        double ccy = cm.M00 > 0 ? cm.M01 / cm.M00 : cS.Height * 0.5;

        double bestScore = double.MaxValue, bestAng = 0, bestTx = 0, bestTy = 0;
        foreach (double ang in new[] { 0.0, -1, 1, -2, 2, -3, 3, -4, 4 })
        {
            using var rot = Cv2.GetRotationMatrix2D(new Point2f((float)gcx, (float)gcy), ang, 1);
            // 旋转后质心落在哪，就把整张图平移到当前件质心
            double nx = rot.At<double>(0, 0) * gcx + rot.At<double>(0, 1) * gcy + rot.At<double>(0, 2);
            double ny = rot.At<double>(1, 0) * gcx + rot.At<double>(1, 1) * gcy + rot.At<double>(1, 2);
            double bx = rot.At<double>(0, 2) + (ccx - nx), by = rot.At<double>(1, 2) + (ccy - ny);
            for (int ox = -3; ox <= 3; ox++)
            for (int oy = -3; oy <= 3; oy++)
            {
                using var t = rot.Clone();
                t.At<double>(0, 2) = bx + ox;
                t.At<double>(1, 2) = by + oy;
                using var cand = new Mat();
                Cv2.WarpAffine(gS, cand, t, cS.Size(), InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
                using var xr = new Mat();
                Cv2.BitwiseXor(cS, cand, xr);
                double v = Cv2.CountNonZero(xr);
                if (v < bestScore) { bestScore = v; bestAng = ang; bestTx = t.At<double>(0, 2); bestTy = t.At<double>(1, 2); }
            }
        }

        // 换算回全分辨率：线性部分不变，平移量乘回缩放倍数
        using var baseT = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
        using (var rotFull = Cv2.GetRotationMatrix2D(new Point2f((float)(gcx * sc), (float)(gcy * sc)), bestAng, 1))
            rotFull.CopyTo(baseT);
        baseT.At<double>(0, 2) = bestTx * sc;
        baseT.At<double>(1, 2) = bestTy * sc;

        var bestT = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));   // 交给调用方释放，不能 using
        baseT.CopyTo(bestT);
        long best = long.MaxValue;
        for (int ox = -6; ox <= 6; ox += 2)
        for (int oy = -6; oy <= 6; oy += 2)
        {
            using var t = baseT.Clone();
            t.At<double>(0, 2) += ox;
            t.At<double>(1, 2) += oy;
            using var cand = new Mat();
            Cv2.WarpAffine(goldMask, cand, t, curMask.Size(),
                InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
            using var xr = new Mat();
            Cv2.BitwiseXor(curMask, cand, xr);
            long v = Cv2.CountNonZero(xr);
            if (v < best) { best = v; t.CopyTo(bestT); }
        }
        return bestT;
    }

    /// <summary>ROI 内做灰度差分：标准图对齐后和检测图逐像素比，差得多的连通块就是缺料/多料。</summary>
    private static void RoiDiff(Mat curGray, Mat stdGray, Mat curMask, Mat stdMask,
        Mat validFull, Mat band, Rect roi,
        double grayThreshold, int openK, double minArea, List<ContourDefectSpot> spots)
    {
        using var cur = new Mat(curGray, roi);
        using var std = new Mat(stdGray, roi);
        using var curM = new Mat(curMask, roi);
        using var stdM = new Mat(stdMask, roi);

        // 先轻微模糊，压掉传感器噪点，不然浅色凸起（只差十几级灰度）会被噪点淹没
        using var curB = new Mat();
        using var stdB = new Mat();
        Cv2.GaussianBlur(cur, curB, new Size(3, 3), 0);
        Cv2.GaussianBlur(std, stdB, new Size(3, 3), 0);

        using var diff = new Mat();
        Cv2.Absdiff(curB, stdB, diff);
        int th = (int)Math.Clamp(Math.Round(grayThreshold), 1, 255);
        Cv2.Threshold(diff, diff, th, 255, ThresholdTypes.Binary);

        using (var validRoi = new Mat(validFull, roi))
            Cv2.BitwiseAnd(diff, validRoi, diff);
        using (var bandRoi = new Mat(band, roi))
            Cv2.BitwiseAnd(diff, bandRoi, diff);

        if (openK >= 3)
        {
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(openK, openK));
            Cv2.MorphologyEx(diff, diff, MorphTypes.Open, kernel);
        }

        double maxArea = roi.Width * roi.Height * 0.8;
        Cv2.FindContours(diff, out var contours, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var c in contours)
        {
            double area = Cv2.ContourArea(c);
            if (area < minArea || area > maxArea) continue;

            using var comp = new Mat(diff.Size(), MatType.CV_8UC1, Scalar.All(0));
            Cv2.DrawContours(comp, new[] { c }, -1, Scalar.All(255), -1);
            using var curPart = new Mat();
            using var stdPart = new Mat();
            Cv2.BitwiseAnd(curM, comp, curPart);
            Cv2.BitwiseAnd(stdM, comp, stdPart);
            int curCnt = Cv2.CountNonZero(curPart);
            int stdCnt = Cv2.CountNonZero(stdPart);

            string kind;
            if (Math.Abs(curCnt - stdCnt) > area * 0.2)
                kind = curCnt > stdCnt ? "凸出" : "缺失";
            else
            {
                // 两边都被抠成背景（浅色凸起就是这样）：只能看谁更暗，更暗=多了一层东西
                double curMean = Cv2.Mean(cur, comp).Val0;
                double stdMean = Cv2.Mean(std, comp).Val0;
                kind = curMean < stdMean ? "凸出" : "缺失";
            }

            var pts = c.Select(pt => new Point(pt.X + roi.X, pt.Y + roi.Y)).ToArray();
            var r = Cv2.BoundingRect(pts);
            if (r.Width < 1 || r.Height < 1) continue;
            spots.Add(new ContourDefectSpot(r.X, r.Y, r.Width, r.Height, area, kind, pts));
        }
    }

    /// <summary>工件外轮廓内外各 r 像素的一条带：长宽都是 2r+1 的椭圆核膨胀减腐蚀。</summary>
    private static Mat BandMask(Mat mask, int r)
    {
        using var k = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(r * 2 + 1, r * 2 + 1));
        var outer = new Mat();
        Cv2.Dilate(mask, outer, k);
        using var inner = new Mat();
        Cv2.Erode(mask, inner, k);
        using var invInner = new Mat();
        Cv2.BitwiseNot(inner, invInner);
        Cv2.BitwiseAnd(outer, invInner, outer);
        return outer;
    }

    private static void Collect(Mat diff, string kind, double minArea, double maxArea,
        int ox, int oy, List<ContourDefectSpot> spots)
    {
        Cv2.FindContours(diff, out var contours, out _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var c in contours)
        {
            double area = Cv2.ContourArea(c);
            if (area < minArea || area > maxArea) continue;
            var pts = c.Select(pt => new Point(pt.X + ox, pt.Y + oy)).ToArray();
            var r = Cv2.BoundingRect(pts);
            if (r.Width < 1 || r.Height < 1) continue;
            spots.Add(new ContourDefectSpot(r.X, r.Y, r.Width, r.Height, area, kind, pts));
        }
    }

    /// <summary>按背景亮度抠出深色工件，只留最大外轮廓；内孔、反光、背景横线都不参与。</summary>
    private static bool PartMask(Mat img, Mat mask, out Point[] contour)
    {
        contour = Array.Empty<Point>();
        using var gray = new Mat();
        if (img.Channels() == 3) Cv2.CvtColor(img, gray, ColorConversionCodes.BGR2GRAY);
        else img.CopyTo(gray);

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
