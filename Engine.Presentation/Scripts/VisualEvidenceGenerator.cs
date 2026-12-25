using System;
using Core.LLMBridge;
using Godot;

namespace Engine.Presentation.UI;

/// <summary>
/// 按需局部多模态图像引擎（224×224 极简特征图，彻底替代全屏大截图）：
/// 1. 神秘视觉物证图生成器：按灾难类型与世界种子动态绘制纯文字无法完整描述的科学图像
///    （异常频谱示波图 / 显微镜变异菌株切片图 / 地下高压管网热力图），交由视觉大模型自己“读图找规律”；
/// 2. 无 UI 局部特写 ROI 裁剪器：按 NPC 3D 屏幕投影坐标只裁周边 224×224 纯净画面（严格剔除左右上下所有 HUD 按钮与文字）。
/// </summary>
public static class VisualEvidenceGenerator
{
	public const int TargetSize = 224;

	/// <summary>
	/// 根据本局灾难与随机种子生成专属 224×224 神秘视觉物证图（同时返回 Image 供左侧观察预览窗展示）
	/// </summary>
	public static (TargetedVisionPayload Payload, Image PreviewImage) CreateCrisisEvidenceArtifact(string disasterName, int worldSeed)
	{
		var rng = new Random(worldSeed ^ 0x4E81C3);
		var img = Image.CreateEmpty(TargetSize, TargetSize, false, Image.Format.Rgb8);
		string caption;

		if (disasterName.Contains("战争", StringComparison.Ordinal) || disasterName.Contains("外星", StringComparison.Ordinal))
		{
			DrawSpectrumOscilloscope(img, rng);
			caption = "神秘物证图(224x224 异常脉冲频谱示波图): 文字无法描述波形规律，请观察图中青/金脉冲波峰数量、是否冲破红色警戒线及角落高亮方位，写入visualNote并用于推理！";
		}
		else if (disasterName.Contains("瘟疫", StringComparison.Ordinal) || disasterName.Contains("僵尸", StringComparison.Ordinal))
		{
			DrawBioMicroscopeSlide(img, rng);
			caption = "神秘物证图(224x224 显微镜异常样本切片图): 文字无法描述显微形态，请观察图中红色变异菌簇聚集区与青色抑制光圈的接触反应，写入visualNote并推导阻断方向！";
		}
		else
		{
			DrawUndergroundThermalMap(img, rng);
			caption = "神秘物证图(224x224 地下管网与高压热力示意图): 文字无法描述空间分布，请观察图中橙红高压爆燃热点位于哪个象限、绿色安全泄压阀位于哪一侧，写入visualNote并制定方案！";
		}

		byte[] jpg = img.SaveJpgToBuffer(0.76f);
		string b64 = Convert.ToBase64String(jpg);
		return (new TargetedVisionPayload(TargetedVisionKind.CrisisEvidenceArtifact, b64, caption), img);
	}

	/// <summary>
	/// 从 3D 视口中严格避开左右上下 HUD 区域，只围绕目标屏幕坐标裁剪干净的 224×224 局部特写图（省 60%+ 视觉 Token！）
	/// </summary>
	public static (TargetedVisionPayload Payload, Image PreviewImage)? CropLocalRoi(
		Image? fullViewportImage,
		Vector2 targetScreenPos,
		bool isTargetOnScreen,
		string npcLabel,
		string focusReason)
	{
		if (fullViewportImage == null) return null;
		int w = fullViewportImage.GetWidth();
		int h = fullViewportImage.GetHeight();
		if (w < 300 || h < 300) return null;

		// 剔除左侧控制面板、右侧透视栏、顶部状态栏与底部动态广场，界定纯净 3D 安全画布区
		int safeLeft = Math.Min(w / 4, 330);
		int safeRight = Math.Max(safeLeft + 240, w - Math.Min(w / 3, 415));
		int safeTop = Math.Min(h / 10, 62);
		int safeBottom = Math.Max(safeTop + 240, h - Math.Min(h / 3, 245));

		int availW = safeRight - safeLeft;
		int availH = safeBottom - safeTop;
		int cropDim = Math.Clamp(Math.Min(availW, availH) * 55 / 100, 224, 360);
		cropDim = Math.Min(cropDim, Math.Min(availW, availH));

		float cx = isTargetOnScreen
			? Math.Clamp(targetScreenPos.X, safeLeft + cropDim * 0.5f, safeRight - cropDim * 0.5f)
			: (safeLeft + safeRight) * 0.5f;
		float cy = isTargetOnScreen
			? Math.Clamp(targetScreenPos.Y, safeTop + cropDim * 0.5f, safeBottom - cropDim * 0.5f)
			: (safeTop + safeBottom) * 0.5f;

		int rx = Math.Clamp((int)(cx - cropDim * 0.5f), 0, Math.Max(0, w - cropDim));
		int ry = Math.Clamp((int)(cy - cropDim * 0.5f), 0, Math.Max(0, h - cropDim));

		var roi = fullViewportImage.GetRegion(new Rect2I(rx, ry, cropDim, cropDim));
		if (roi.GetWidth() != TargetSize || roi.GetHeight() != TargetSize)
			roi.Resize(TargetSize, TargetSize, Image.Interpolation.Bilinear);

		byte[] jpg = roi.SaveJpgToBuffer(0.72f);
		if (jpg == null || jpg.Length == 0) return null;

		string caption = $"局部3D特写(224x224·已裁去全部UI): 聚焦{npcLabel}周边现场（{focusReason}），请直接观察图中火焰/烟雾/道路拥堵/人物聚集情况写入visualNote！";
		return (new TargetedVisionPayload(TargetedVisionKind.LocalHazardOrItemRoi, Convert.ToBase64String(jpg), caption), roi);
	}

	private static void DrawSpectrumOscilloscope(Image img, Random rng)
	{
		img.Fill(new Color(0.04f, 0.08f, 0.13f));
		var gridCol = new Color(0.10f, 0.22f, 0.30f);
		for (int g = 28; g < TargetSize; g += 28)
		{
			DrawLine(img, g, 0, g, TargetSize - 1, gridCol);
			DrawLine(img, 0, g, TargetSize - 1, g, gridCol);
		}

		// 红色高危阈值警戒线
		int threshY = 66;
		DrawLine(img, 8, threshY, TargetSize - 9, threshY, new Color(0.95f, 0.26f, 0.28f));
		DrawLine(img, 8, threshY + 1, TargetSize - 9, threshY + 1, new Color(0.95f, 0.26f, 0.28f));

		// 随机生成 3~5 个规律脉冲尖峰（质数/谐波特征，每局不同！）
		int peakCount = rng.Next(3, 6);
		var peakXs = new int[peakCount];
		int step = (TargetSize - 44) / Math.Max(1, peakCount);
		for (int p = 0; p < peakCount; p++)
			peakXs[p] = 28 + p * step + rng.Next(-6, 7);

		int prevY = 165;
		var waveCol = new Color(0.24f, 0.94f, 0.96f);
		var hotPeakCol = new Color(1.0f, 0.84f, 0.24f);
		for (int x = 6; x < TargetSize - 6; x++)
		{
			float amp = 165f + MathF.Sin(x * 0.19f) * 6f;
			bool inPeak = false;
			for (int p = 0; p < peakCount; p++)
			{
				float dist = MathF.Abs(x - peakXs[p]);
				if (dist < 14f)
				{
					float h = (1f - dist / 14f) * (108f + (p % 2) * 20f);
					amp = MathF.Min(amp, 165f - h);
					if (amp < threshY + 10) inPeak = true;
				}
			}
			int curY = Math.Clamp((int)amp, 14, TargetSize - 14);
			Color c = inPeak ? hotPeakCol : waveCol;
			DrawThickPoint(img, x, curY, c, 1);
			DrawLine(img, x - 1, prevY, x, curY, c);
			prevY = curY;
		}

		// 角落随机标记异常来源方位象限（高亮绿/黄圆点标识）
		int corner = rng.Next(0, 4);
		int bx = (corner & 1) == 0 ? 26 : TargetSize - 26;
		int by = (corner & 2) == 0 ? 26 : TargetSize - 26;
		FillCircle(img, bx, by, 10, new Color(0.98f, 0.72f, 0.16f));
		FillCircle(img, bx, by, 5, new Color(0.98f, 0.25f, 0.25f));
	}

	private static void DrawBioMicroscopeSlide(Image img, Random rng)
	{
		img.Fill(new Color(0.03f, 0.05f, 0.09f));
		int cx = TargetSize / 2;
		int cy = TargetSize / 2;
		// 圆形显微镜明亮视野
		FillCircle(img, cx, cy, 98, new Color(0.11f, 0.19f, 0.27f));
		DrawCircleRing(img, cx, cy, 98, 2, new Color(0.42f, 0.76f, 0.90f));

		// 健康蓝色细胞背景
		var healthyCol = new Color(0.28f, 0.66f, 0.92f);
		for (int i = 0; i < 18; i++)
		{
			float ang = (float)(rng.NextDouble() * Math.PI * 2);
			float r = 18f + (float)rng.NextDouble() * 68f;
			FillCircle(img, cx + (int)(MathF.Cos(ang) * r), cy + (int)(MathF.Sin(ang) * r), rng.Next(5, 9), healthyCol);
		}

		// 变异红/紫簇状菌株聚集核心（随机偏移象限）
		float mAng = (float)(rng.NextDouble() * Math.PI * 2);
		int mx = cx + (int)(MathF.Cos(mAng) * 34f);
		int my = cy + (int)(MathF.Sin(mAng) * 34f);
		for (int k = 0; k < 10; k++)
		{
			int ox = mx + rng.Next(-22, 23);
			int oy = my + rng.Next(-22, 23);
			FillCircle(img, ox, oy, rng.Next(7, 13), new Color(0.94f, 0.22f, 0.34f));
			FillCircle(img, ox, oy, 3, new Color(1.0f, 0.85f, 0.35f));
		}

		// 青绿色化学抑制试液滴落形成的透明抑菌圈（直观看见它能逼退红菌！）
		int ix = cx - (int)(MathF.Cos(mAng) * 30f);
		int iy = cy - (int)(MathF.Sin(mAng) * 30f);
		FillCircle(img, ix, iy, 32, new Color(0.16f, 0.56f, 0.52f));
		DrawCircleRing(img, ix, iy, 34, 3, new Color(0.36f, 0.98f, 0.78f));
		FillCircle(img, ix, iy, 8, new Color(0.84f, 1.0f, 0.94f));
	}

	private static void DrawUndergroundThermalMap(Image img, Random rng)
	{
		img.Fill(new Color(0.06f, 0.08f, 0.14f));
		var pipeCol = new Color(0.28f, 0.44f, 0.62f);

		// 绘制城市地下横纵高压管网干线
		for (int p = 32; p < TargetSize; p += 40)
		{
			DrawLine(img, 12, p, TargetSize - 12, p, pipeCol);
			DrawLine(img, 12, p + 1, TargetSize - 12, p + 1, pipeCol);
			DrawLine(img, p, 12, p, TargetSize - 12, pipeCol);
			DrawLine(img, p + 1, 12, p + 1, TargetSize - 12, pipeCol);
		}

		// 随机选 2 个交叉节点作为红热高压过载爆燃点
		int hotX = 32 + rng.Next(0, 4) * 40;
		int hotY = 32 + rng.Next(0, 4) * 40;
		FillCircle(img, hotX, hotY, 32, new Color(0.75f, 0.18f, 0.10f));
		FillCircle(img, hotX, hotY, 19, new Color(0.98f, 0.46f, 0.12f));
		FillCircle(img, hotX, hotY, 9, new Color(1.0f, 0.94f, 0.42f));

		// 对角安全侧绘制 2 个亮绿色泄压主阀节点
		int safeX = hotX < TargetSize / 2 ? 152 : 32;
		int safeY = hotY < TargetSize / 2 ? 152 : 32;
		FillCircle(img, safeX, safeY, 15, new Color(0.16f, 0.86f, 0.46f));
		DrawCircleRing(img, safeX, safeY, 22, 2, new Color(0.45f, 1.0f, 0.72f));
		DrawLine(img, hotX, hotY, safeX, safeY, new Color(0.98f, 0.84f, 0.28f));
	}

	private static void FillCircle(Image img, int cx, int cy, int r, Color col)
	{
		int r2 = r * r;
		int x0 = Math.Max(0, cx - r), x1 = Math.Min(TargetSize - 1, cx + r);
		int y0 = Math.Max(0, cy - r), y1 = Math.Min(TargetSize - 1, cy + r);
		for (int y = y0; y <= y1; y++)
		{
			int dy = y - cy;
			for (int x = x0; x <= x1; x++)
			{
				int dx = x - cx;
				if (dx * dx + dy * dy <= r2)
					img.SetPixel(x, y, col);
			}
		}
	}

	private static void DrawCircleRing(Image img, int cx, int cy, int r, int thickness, Color col)
	{
		int rOut2 = (r + thickness) * (r + thickness);
		int rIn2 = Math.Max(0, r - thickness) * Math.Max(0, r - thickness);
		int x0 = Math.Max(0, cx - r - thickness), x1 = Math.Min(TargetSize - 1, cx + r + thickness);
		int y0 = Math.Max(0, cy - r - thickness), y1 = Math.Min(TargetSize - 1, cy + r + thickness);
		for (int y = y0; y <= y1; y++)
		{
			int dy = y - cy;
			for (int x = x0; x <= x1; x++)
			{
				int dx = x - cx;
				int d2 = dx * dx + dy * dy;
				if (d2 <= rOut2 && d2 >= rIn2)
					img.SetPixel(x, y, col);
			}
		}
	}

	private static void DrawThickPoint(Image img, int cx, int cy, Color col, int rad)
	{
		for (int dy = -rad; dy <= rad; dy++)
		{
			int y = cy + dy;
			if (y < 0 || y >= TargetSize) continue;
			for (int dx = -rad; dx <= rad; dx++)
			{
				int x = cx + dx;
				if (x >= 0 && x < TargetSize) img.SetPixel(x, y, col);
			}
		}
	}

	private static void DrawLine(Image img, int x0, int y0, int x1, int y1, Color col)
	{
		int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
		int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
		int err = dx + dy;
		while (true)
		{
			if (x0 >= 0 && x0 < TargetSize && y0 >= 0 && y0 < TargetSize)
				img.SetPixel(x0, y0, col);
			if (x0 == x1 && y0 == y1) break;
			int e2 = 2 * err;
			if (e2 >= dy) { err += dy; x0 += sx; }
			if (e2 <= dx) { err += dx; y0 += sy; }
		}
	}
}
