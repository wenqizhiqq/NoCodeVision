using System;
using System.Collections.Generic;
using OpenCvSharp;

namespace NoCodeVision.Vision;

/// <summary>一条疑似划痕：外接框 + 长度 + 线宽（都按原图像素返回）。</summary>
public sealed record ScratchLine(double X, double Y, double W, double H, double Length, double Width, double Area);

/// <summary>找划痕的参数。</summary>
public sealed class ScratchParam
{
    /// <summary>灵敏度 0~100，越大阈值越低、越容易找出细线。</summary>
    public double Sensitivity { get; set; } = 80;

    /// <summary>比这短的不要（原图像素）。</summary>
    public double MinLength { get; set; } = 300;

    /// <summary>比这粗的不算划痕（原图像素，管壁/倒角那种宽边会被挡掉）。</summary>
    public double MaxWidth { get; set; } = 44;

    /// <summary>外接框里线条占的比例上限：划痕是细线，占比低；实心块（字、条码）占比高。</summary>
    public double MaxFill { get; set; } = 0.18;

    /// <summary>划痕粗细：0=细划痕（1~3 像素宽）1=一般 2=粗划痕。</summary>
    public int Mode { get; set; } = 1;

    /// <summary>偏离直线的比例下限（0.05=5%）：标签边框、面板凹槽是笔直的线，偏离小会被挡掉；填 0 不挡。</summary>
    public double MinBend { get; set; } = 0.05;

    /// <summary>框起来只看这一块（null = 整张图）。</summary>
    public Rect? Roi { get; set; }
}

/// <summary>
/// 免训练的「找划痕」：不需要标准图、不需要训练。
/// 做法：黑帽（比周围暗的细线会被提亮）→ 阈值 → 连通域 →
/// 按「长、细、不实心、不围成一圈」四个条件留下真正的线条。
/// 细划痕按原分辨率算（缩一半会把它抹掉），一般/粗划痕用半分辨率（快 4 倍）；
/// 参数都按原图像素给，内部分别换算。
/// </summary>
public static class ScratchFinder
{
    /// <summary>打开后每个候选框的判定过程打到控制台，调参时用（默认关）。</summary>
    public static bool Trace;

    /// <summary>细划痕线形匹配滤波的方向核长度（原图像素，奇数）。</summary>
    private const int MatchLen = 7;

    private static void T(string s) { if (Trace) System.Console.WriteLine("   [dbg] " + s); }

    public static (List<ScratchLine> lines, Mat response, string note) Find(Mat src, ScratchParam p)
    {
        var lines = new List<ScratchLine>();
        var resp = new Mat();
        if (src == null || src.Empty()) return (lines, resp, "没有图");

        // 细划痕只有 1~3 像素宽，缩一半就只剩 1 像素、对比度也掉一半，淡淡的一条就没了；
        // 所以细划痕按原分辨率算，一般/粗划痕才用半分辨率（快 4 倍）
        double WorkScale = p.Mode <= 0 ? 1.0 : 0.5;

        using var gray = ToGray(src);
        int sw = Math.Max(1, (int)Math.Round(gray.Width * WorkScale));
        int sh = Math.Max(1, (int)Math.Round(gray.Height * WorkScale));
        using var small = new Mat();
        Cv2.Resize(gray, small, new Size(sw, sh), 0, 0, InterpolationFlags.Area);

        // 只看框里的那块
        Rect roi = new(0, 0, sw, sh);
        if (p.Roi is { } r && r.Width > 2 && r.Height > 2)
        {
            int x = (int)Math.Clamp(Math.Round(r.X * WorkScale), 0, Math.Max(0, sw - 4));
            int y = (int)Math.Clamp(Math.Round(r.Y * WorkScale), 0, Math.Max(0, sh - 4));
            int w = (int)Math.Clamp(Math.Round(r.Width * WorkScale), 4, sw - x);
            int h = (int)Math.Clamp(Math.Round(r.Height * WorkScale), 4, sh - y);
            roi = new Rect(x, y, w, h);
        }
        using var work = new Mat(small, roi);

        using var g = new Mat();
        Cv2.GaussianBlur(work, g, new Size(3, 3), 0, 0, BorderTypes.Reflect);
        // 黑帽核比划痕宽一点才压得住：细划痕用 9（原分辨率），一般 21、粗的 31（半分辨率）
        int hatK = p.Mode <= 0 ? 9 : p.Mode >= 2 ? 31 : 21;
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(hatK, hatK));
        using var bh = new Mat();
        Cv2.MorphologyEx(g, bh, MorphTypes.BlackHat, kernel);

        // 白噪声经黑帽后同样是「比周围暗的细结构」，光靠阈值分不开：噪声 σ=3 时响应就有 8~9 级，
        // 比淡划痕的 10 级差不了多少。区别在形状——噪声是各方向都有的团块，划痕只在一个方向连着。
        // 所以沿 0/45/90/135 各做一次「沿线取最小」（1 像素宽、长 7 的线形核腐蚀）：
        // 整条线都在阈值以上的才留得下来，团块被磨平。
        var angs = new[] { 0.0, 45.0, 90.0, 135.0 };
        using var bf = new Mat(bh.Size(), MatType.CV_8UC1, Scalar.All(0));
        int skipDir = -1;
        if (p.Mode <= 0)
        {
            var dirs = new Mat[4];
            var sums = new double[4];
            for (int k = 0; k < 4; k++)
            {
                using var mk = LineKernel(MatchLen, angs[k]);
                dirs[k] = new Mat();
                Cv2.Erode(bh, dirs[k], mk);
                sums[k] = Cv2.Sum(dirs[k]).Val0;
            }

            // 拉丝 / 铣削 / 车刀纹都是「同一方向的密集短纹」，会在某一个方向的线形核上普遍起响应，
            // 而划痕是另一个方向的孤立长线。哪个方向的总响应明显最大就认定是纹理方向，让它不参与——
            // 否则满屏纹理会把噪声底抬得比划痕还高，真划痕一起被压死。
            // 门限 1.35 是量出来的：没有纹理的图四个方向基本持平（1.00~1.08），有纹理的到 1.67 以上
            int best = 0;
            for (int k = 1; k < 4; k++) if (sums[k] > sums[best]) best = k;
            int second = best == 0 ? 1 : 0;
            for (int k = 0; k < 4; k++) if (k != best && sums[k] > sums[second]) second = k;
            bool textured = sums[best] >= 1.35 * Math.Max(1.0, sums[second]);
            if (textured) skipDir = best;
            T($"dirSum={sums[0]:F0}/{sums[1]:F0}/{sums[2]:F0}/{sums[3]:F0} 主方向={angs[best]}° 纹理={textured}");

            for (int k = 0; k < 4; k++)
            {
                if (k != skipDir) Cv2.Max(bf, dirs[k], bf);
                dirs[k].Dispose();
            }
        }
        else bh.CopyTo(bf);
        bf.CopyTo(resp);

        // 细划痕跟背景常常只差十来级灰度，阈值下限压到 3；灵敏度 100 就是"提出来就认"。
        // 细划痕的信噪比本来就低（淡线峰值 8~10 级，噪声 P99 就有 5 级），阈值涨一点就整条断掉，
        // 所以它的灵敏度曲线要放缓（每 10 点灵敏度只差 1 级），一般/粗划痕才按 0.5/点
        double sens = Math.Clamp(p.Sensitivity, 0, 100);
        double th = p.Mode <= 0 ? 3.0 + (100.0 - sens) * 0.07 : 5.0 + (100.0 - sens) * 0.50;
        if (p.Mode <= 0)
        {
            // 光有固定阈值不行：噪声小的图响应本来就只有 2~3 级，噪声大的图（σ5）整体抬到 8 级，
            // 同一个阈值在噪声大的图上会让噪声糊成一片。所以再压一条「响应的 98 分位」当噪声底，
            // 阈值取两者较大值——图越干净阈值越低，图越脏阈值自动跟着抬。
            double noiseHigh = Percentile8U(bf, 0.98);
            T($"noiseP50={Percentile8U(bf, 0.50):F0} P75={Percentile8U(bf, 0.75):F0} P90={Percentile8U(bf, 0.90):F0} P95={Percentile8U(bf, 0.95):F0} P98={noiseHigh:F0} userTh={th:F2}");
            th = Math.Max(th, noiseHigh);
        }
        using var bin = new Mat();
        Cv2.Threshold(bf, bin, th, 255, ThresholdTypes.Binary);
        // 淡划痕在噪声里还是会断成好几截，断一节就短一截、过不了长度门槛：
        // 沿 0/45/90/135 各做一次「线形核闭运算」，把同一条线顺着方向接起来（不会把旁边的东西糊成一片）
        int gapLen = p.Mode <= 0 ? 15 : 21;
        // 有拉丝纹的图上，15 像素的线形闭运算会把纹理的零散残留顺着方向串成一条条「假长线」，
        // 串出来的东西几何上跟真划痕几乎一样，后面怎么筛都分不开。所以这种图上只接短断口。
        if (skipDir >= 0) gapLen = 7;
        foreach (var ang in new[] { 0.0, 45.0, 90.0, 135.0 })
        {
            using var lk = LineKernel(gapLen, ang);
            Cv2.MorphologyEx(bin, bin, MorphTypes.Close, lk);
        }

        int closeK = p.Mode <= 0 ? 3 : 5;
        using var k5 = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(closeK, closeK));
        Cv2.MorphologyEx(bin, bin, MorphTypes.Close, k5);

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        int n = Cv2.ConnectedComponentsWithStats(bin, labels, stats, centroids, PixelConnectivity.Connectivity8);

        double minLen = Math.Max(8.0, p.MinLength * WorkScale);
        double maxW = Math.Max(1.5, p.MaxWidth * WorkScale);
        double maxFill = p.Mode <= 0 ? 0.85 : p.MaxFill;
        double inv = 1.0 / WorkScale;

        for (int i = 1; i < n; i++)
        {
            int x = stats.At<int>(i, 0), y = stats.At<int>(i, 1);
            int w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            int area = stats.At<int>(i, 4);
            // 细划痕本来就又细又短，面积门槛跟着放宽
            if (area < (p.Mode <= 0 ? 40 : 120) || w < 2 || h < 2) continue;

            double len = Math.Sqrt((double)w * w + (double)h * h);
            if (len < minLen) continue;
            T($"comp{i} box=({x},{y},{w}x{h}) area={area} len={len:F0}");
            double fill = area / (double)(w * h);
            // 实心块（字、条码块）要挡；但横平竖直的长条，外接框本来就贴着线，fill 天然接近 1，不能按 fill 挡，
            // 只有「两个方向都不细」的才算块
            if (fill > maxFill && Math.Min(w, h) > Math.Max(6.0, maxW * 0.5)) { T($"  drop: fill {fill:F2}"); continue; }

            using var roiLabels = new Mat(labels, new Rect(x, y, w, h));
            using var mask = new Mat();
            Cv2.InRange(roiLabels, Scalar.All(i), Scalar.All(i), mask);

            // 噪声凑出来的"假线"在黑帽响应里很弱：真划痕整条都在阈值以上，平均响应明显高于阈值。
            // 注意这里量的是「模糊后的原始黑帽」bh，不是线形滤波后的 bf——bf 是沿线取最小值，
            // 天生比真实响应低一截，拿它判弱会把真线冤枉掉。bf 只负责定阈值和连出区域。
            // 余量按比例算而不是加个固定值——阈值本来就在 3~5 这档，固定加 1.5 会让灵敏度调低时反而更难过
            using (var bhRoi = new Mat(bh, new Rect(x, y, w, h)))
            {
                double mr = Cv2.Mean(bhRoi, mask).Val0;
                // 真划痕整条平均响应在 5 以上，噪声团块只有 1.8~2.6，中间空白很大，余量给 15% 就够分
                double need = p.Mode <= 0 ? th * 1.15 : th + 1.5;
                T($"  meanResp={mr:F2} need={need:F2}");
                if (mr < need) { T("  drop: weak"); continue; }
            }

            // 围成一圈的（面板凹槽、标签边框、零件外轮廓）不算划痕：它们里面包着东西。
            // 判据要同时看绝对面积和外接框占比：真凹槽的洞有上万像素、占满整个框；
            // 而一条弯线经闭运算后也会围出个几十上百像素的小空腔，不能算「围成一圈」
            double holeGate = Math.Max(200.0, 0.15 * w * h);
            Cv2.FindContours(mask, out var cs, out var hier, RetrievalModes.CComp, ContourApproximationModes.ApproxSimple);
            bool hole = false;
            for (int c = 0; c < cs.Length; c++)
            {
                if (hier[c].Parent >= 0 && Cv2.ContourArea(cs[c]) > holeGate) { hole = true; T($"  空洞 area={Cv2.ContourArea(cs[c]):F0} 门槛={holeGate:F0}"); break; }
            }
            if (hole) { T("  drop: hole"); continue; }

            using var dt = new Mat();
            Cv2.DistanceTransform(mask, dt, DistanceTypes.L2, DistanceTransformMasks.Mask3);
            Cv2.MinMaxLoc(dt, out _, out double maxDt);
            double width = 2 * maxDt;
            if (width < (p.Mode <= 0 ? 0.8 : 1.5) || width > maxW) { T($"  drop: width {width:F1} / max {maxW:F1}"); continue; }

            // 弯不弯：把这条线自己拟合一条直线，看最远的点偏离多少
            double bend = 0;
            using (var nz = new Mat())
            {
                Cv2.FindNonZero(mask, nz);
                if (nz.Rows > 2)
                {
                    using var pts = new Mat();
                    nz.ConvertTo(pts, MatType.CV_32F);
                    using var fit = new Mat();
                    Cv2.FitLine(pts, fit, DistanceTypes.L2, 0, 0.01, 0.01);
                    float vx = fit.At<float>(0), vy = fit.At<float>(1);
                    float x0 = fit.At<float>(2), y0 = fit.At<float>(3);
                    double maxDev = 0;
                    for (int k = 0; k < pts.Rows; k++)
                    {
                        var v = pts.At<Vec2f>(k);
                        double d = Math.Abs((v.Item0 - x0) * vy - (v.Item1 - y0) * vx);
                        if (d > maxDev) maxDev = d;
                    }
                    bend = Math.Max(0, maxDev - width / 2) / Math.Max(1.0, len);
                }
            }
            T($"  bend={bend:F3} 判定门槛={th:F1}");
            if (p.MinBend > 0 && bend < p.MinBend) { T($"  drop: bend {bend:F3} < {p.MinBend:F3}"); continue; }

            lines.Add(new ScratchLine(
                (roi.X + x) * inv, (roi.Y + y) * inv, w * inv, h * inv,
                len * inv, width * inv, area * inv * inv));
        }

        lines.Sort((a, b) => b.Length.CompareTo(a.Length));
        string note = $"判定门槛 {th:F0}，找出 {lines.Count} 条";
        return (lines, resp, note);
    }

    /// <summary>把找到的划痕画到图上（红框 + 长度）。</summary>
    public static Mat Draw(Mat src, List<ScratchLine> lines)
    {
        var bgr = new Mat();
        if (src.Channels() == 1) Cv2.CvtColor(src, bgr, ColorConversionCodes.GRAY2BGR);
        else src.CopyTo(bgr);

        int thickness = Math.Max(2, (int)Math.Round(Math.Min(bgr.Width, bgr.Height) / 500.0));
        int labeled = 0;
        foreach (var l in lines)
        {
            var r = new Rect((int)Math.Round(l.X), (int)Math.Round(l.Y),
                             Math.Max(2, (int)Math.Round(l.W)), Math.Max(2, (int)Math.Round(l.H)));
            Cv2.Rectangle(bgr, r, new Scalar(0, 0, 255), thickness);

            // 前 3 条标上「多长、多宽」（Hershey 字体只能写英文，所以用 L/W）
            if (labeled < 3)
            {
                Cv2.PutText(bgr, $"L{l.Length:F0} W{l.Width:F1}",
                    new Point(Math.Max(0, r.X), Math.Max(14, r.Y - 6)),
                    HersheyFonts.HersheySimplex, 0.6, new Scalar(0, 0, 255), Math.Max(1, thickness - 1));
                labeled++;
            }
        }
        return bgr;
    }

    /// <summary>8 位单通道图的 q 分位（用直方图算，整图扫一遍就够）。</summary>
    private static double Percentile8U(Mat m, double q)
    {
        using var h = new Mat();
        Cv2.CalcHist(new[] { m }, new[] { 0 }, null, h, 1, new[] { 256 }, new[] { new Rangef(0, 256) });
        double total = m.Rows * (double)m.Cols * Math.Max(1, m.Channels());
        double target = total * Math.Clamp(q, 0, 1), acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += h.At<float>(i);
            if (acc >= target) return i;
        }
        return 255;
    }

    /// <summary>一条穿过核中心、宽 1 像素、按角度摆的线形结构元（用来顺着方向接断线）。</summary>
    private static Mat LineKernel(int len, double deg)
    {
        len = Math.Max(3, len | 1);
        var k = new Mat(len, len, MatType.CV_8UC1, Scalar.All(0));
        var c = new Point(len / 2, len / 2);
        double r = len / 2.0 - 0.5;
        double rad = deg * Math.PI / 180.0;
        double dx = Math.Cos(rad) * r, dy = Math.Sin(rad) * r;
        Cv2.Line(k, c, new Point((int)Math.Round(c.X + dx), (int)Math.Round(c.Y + dy)), Scalar.All(255), 1);
        Cv2.Line(k, c, new Point((int)Math.Round(c.X - dx), (int)Math.Round(c.Y - dy)), Scalar.All(255), 1);
        return k;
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
