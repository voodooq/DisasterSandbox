using System;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Disasters;
using Godot;

namespace Engine.Presentation.UI;

/// <summary>
/// 按需局部多模态图像引擎（224×224 极简特征图，彻底替代全屏大截图）：
/// 1. 神秘视觉物证图生成器：严格依据本局真实灾难的物理维度特征（生物/毒雾、电磁/动能、热力/管网）绘制局部样本或仪器特征图，
///    严禁凭空捏造与真实地理冲突的假逃生方向图；
/// 2. 无 UI 局部特写 ROI 裁剪器：按 NPC 3D 屏幕投影坐标只裁周边 224×224 纯净画面（严格剔除左右上下所有 HUD 按钮与文字）。
/// </summary>
public static class VisualEvidenceGenerator
{
	public const int TargetSize = 224;

	/// <summary>
	/// 依据当前模拟世界的真实灾难物理特征生成 224×224 局部物证图（忠实映射本局真实物理维度与当前高危区，绝不误导撤离方位）
	/// </summary>
	public static (TargetedVisionPayload Payload, Image PreviewImage) CreateCrisisEvidenceArtifact(
		string disasterName,
		int worldSeed,
		SimulationEngine? engine = null)
	{
		var rng = new Random(worldSeed ^ 0x4E81C3);
		var img = Image.CreateEmpty(TargetSize, TargetSize, false, Image.Format.Rgb8);
		string caption;

		// 优先读取当前真实灾难模块的物理机制维度，不再仅靠硬编码 4 个中文词匹配而对原创灾难全画假管网图
		float bioScore = 0f, empKineticScore = 0f, thermalScore = 0f;
		if (engine != null)
		{
			for (int i = 0; i < engine.Disasters.Count; i++)
			{
				var d = engine.Disasters[i];
				if (d is ProceduralDisasterModule pdm)
				{
					bioScore = MathF.Max(bioScore, MathF.Max(pdm.Profile.ToxicBio, pdm.Profile.BioMutation));
					empKineticScore = MathF.Max(empKineticScore, MathF.Max(pdm.Profile.EmpDisrupt, pdm.Profile.KineticShock));
					thermalScore = MathF.Max(thermalScore, MathF.Max(pdm.Profile.FireHeat, pdm.Profile.ThermalExtreme));
				}
				else if (d is PlagueDisasterModule or ZombieDisasterModule)
				{
					bioScore = MathF.Max(bioScore, 0.9f);
				}
				else if (d is WarBombingModule or AlienInvasionModule)
				{
					empKineticScore = MathF.Max(empKineticScore, 0.9f);
				}
				else if (d is FireDisasterModule)
				{
					thermalScore = MathF.Max(thermalScore, 0.9f);
				}
			}
		}

		bool chooseBio = bioScore >= empKineticScore && bioScore >= thermalScore && bioScore > 0.25f;
		bool chooseSpectrum = !chooseBio && empKineticScore >= thermalScore && empKineticScore > 0.25f;

		if (!chooseBio && !chooseSpectrum && thermalScore <= 0.25f)
		{
			// 无引擎上下文时的兜底名称判断
			if (disasterName.Contains("战争", StringComparison.Ordinal) || disasterName.Contains("外星", StringComparison.Ordinal)
				|| disasterName.Contains("雷", StringComparison.Ordinal) || disasterName.Contains("电磁", StringComparison.Ordinal)
				|| disasterName.Contains("震", StringComparison.Ordinal))
			{
				chooseSpectrum = true;
			}
			else if (disasterName.Contains("瘟疫", StringComparison.Ordinal) || disasterName.Contains("僵尸", StringComparison.Ordinal)
				|| disasterName.Contains("孢子", StringComparison.Ordinal) || disasterName.Contains("毒", StringComparison.Ordinal)
				|| disasterName.Contains("粉", StringComparison.Ordinal) || disasterName.Contains("尘", StringComparison.Ordinal)
				|| disasterName.Contains("晶", StringComparison.Ordinal))
			{
				chooseBio = true;
			}
		}

		if (chooseSpectrum)
		{
			DrawSpectrumOscilloscope(img, rng);
			caption = "局部仪器物证(224x224 异常脉冲频谱示波图): 请观察青/金脉冲波峰规律与红色警戒线，写入visualNote用于分析成因或破解灾前装置。[重要:此为局部仪器波形，不代表城市撤离方向，真实全城灾情方位一律以spatial.sectorHazard为准!]";
		}
		else if (chooseBio)
		{
			DrawBioMicroscopeSlide(img, rng);
			caption = "局部样本物证(224x224 显微镜异常微粒/菌株切片图): 请观察图中红色变异微粒簇与青色抑制环的接触反应，写入visualNote用于推导防护或解谜。[重要:此为显微切片，不代表城市方位，真实全城灾情方位一律以spatial.sectorHazard为准!]";
		}
		else
		{
			DrawRealFieldThermalMonitor(img, engine, rng);
			caption = "城市传感器热力监测图(224x224·上北下南左西右东): 忠实采样当前真实物理场(暗蓝=正常、橙红=当前实测异常区；灾前平静则显示均匀基线与局部地层压力探针)，写入visualNote。[重要:撤离与避险须结合实时spatial.sectorHazard综合判断，勿臆造不存在的泄压安全阀!]";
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

	/// <summary>
	/// 忠实映射当前模拟网格真实物理热力/灾害场（上北下南左西右东），彻底杜绝随机捏造假热点/假安全阀误导全城 AI
	/// </summary>
	private static void DrawRealFieldThermalMonitor(Image img, SimulationEngine? engine, Random rng)
	{
		img.Fill(new Color(0.05f, 0.08f, 0.14f));
		var gridCol = new Color(0.16f, 0.28f, 0.42f);

		// 传感器经纬刻度线
		for (int p = 28; p < TargetSize; p += 28)
		{
			DrawLine(img, 8, p, TargetSize - 9, p, gridCol);
			DrawLine(img, p, 8, p, TargetSize - 9, gridCol);
		}

		if (engine != null)
		{
			var grid = engine.Grid;
			int res = grid.Resolution;
			float cellPx = (TargetSize - 16f) / Math.Max(1, res);
			bool anyActiveHazard = false;

			for (int gz = 0; gz < res; gz++)
			{
				for (int gx = 0; gx < res; gx++)
				{
					int idx = gz * res + gx;
					float h = MathF.Max(
						grid.FireIntensity[idx],
						MathF.Max(grid.AnomalyHazard[idx], grid.PathogenDensity[idx] * 0.7f));
					if (h <= 0.08f) continue;
					anyActiveHazard = true;

					int cx = 8 + (int)((gx + 0.5f) * cellPx);
					int cy = 8 + (int)((gz + 0.5f) * cellPx);
					int r = Math.Max(3, (int)(cellPx * 0.65f));
					Color c = h >= 0.60f
						? new Color(0.98f, 0.36f, 0.14f)
						: new Color(0.88f, 0.66f, 0.16f);
					FillCircle(img, cx, cy, r, c);
				}
			}

			// 灾前尚未爆发时：忠实绘制平稳基线波形而非虚构假热点象限，避免 AI 把虚构坐标当成逃生方向
			if (!anyActiveHazard)
			{
				int baseY = TargetSize / 2 + 12;
				var baselineCol = new Color(0.28f, 0.78f, 0.90f);
				int prevY = baseY;
				for (int x = 12; x < TargetSize - 12; x++)
				{
					float jitter = MathF.Sin(x * 0.14f + (float)rng.NextDouble() * 0.5f) * 8f;
					int cy = Math.Clamp((int)(baseY + jitter), 24, TargetSize - 24);
					DrawLine(img, x - 1, prevY, x, cy, baselineCol);
					prevY = cy;
				}
				DrawCircleRing(img, TargetSize / 2, TargetSize / 2, 34, 2, new Color(0.95f, 0.72f, 0.22f));
			}
		}
		else
		{
			DrawCircleRing(img, TargetSize / 2, TargetSize / 2, 34, 2, new Color(0.95f, 0.72f, 0.22f));
		}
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
