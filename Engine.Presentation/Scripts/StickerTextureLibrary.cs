using System;
using System.Collections.Generic;
using Godot;

namespace Engine.Presentation.UI;

/// <summary>
/// 纯代码程序化高清彩色图片表情包贴纸库（12 款 64×64 抗锯齿矢量贴纸纹理，零外部 PNG 依赖）：
/// 用于在 3D NPC/KOL 头顶气泡与左下角全城实时互动聊天窗中呈现生动的图片表情互动！
/// </summary>
public static class StickerTextureLibrary
{
	private static readonly Dictionary<string, ImageTexture> Cache = new(StringComparer.OrdinalIgnoreCase);
	private static bool _initialized;

	public static Texture2D GetSticker(string? stickerId)
	{
		EnsureInitialized();
		if (!string.IsNullOrWhiteSpace(stickerId) && Cache.TryGetValue(stickerId.Trim(), out var tex))
			return tex;
		return Cache["salute_rally"];
	}

	private static void EnsureInitialized()
	{
		if (_initialized) return;
		_initialized = true;

		Cache["fire_panic"]   = BuildSticker(new Color(0.95f, 0.34f, 0.14f), new Color(1.00f, 0.72f, 0.22f), DrawFirePanic);
		Cache["salute_rally"] = BuildSticker(new Color(0.12f, 0.62f, 0.92f), new Color(0.42f, 0.90f, 1.00f), DrawSaluteRally);
		Cache["skeptic_eye"]  = BuildSticker(new Color(0.44f, 0.38f, 0.72f), new Color(0.76f, 0.72f, 0.96f), DrawSkepticEye);
		Cache["angry_fight"]  = BuildSticker(new Color(0.84f, 0.14f, 0.20f), new Color(1.00f, 0.44f, 0.36f), DrawAngryFight);
		Cache["craft_idea"]   = BuildSticker(new Color(0.95f, 0.74f, 0.12f), new Color(1.00f, 0.94f, 0.48f), DrawCraftIdea);
		Cache["medic_heart"]  = BuildSticker(new Color(0.14f, 0.74f, 0.56f), new Color(0.45f, 0.96f, 0.76f), DrawMedicHeart);
		Cache["hungry_cry"]   = BuildSticker(new Color(0.24f, 0.48f, 0.84f), new Color(0.56f, 0.80f, 1.00f), DrawHungryCry);
		Cache["ally_shake"]   = BuildSticker(new Color(0.16f, 0.70f, 0.42f), new Color(0.52f, 0.94f, 0.64f), DrawAllyShake);
		Cache["knife_betray"] = BuildSticker(new Color(0.26f, 0.12f, 0.38f), new Color(0.74f, 0.26f, 0.88f), DrawKnifeBetray);
		Cache["car_go"]       = BuildSticker(new Color(0.92f, 0.50f, 0.12f), new Color(1.00f, 0.82f, 0.32f), DrawCarGo);
		Cache["sos_help"]     = BuildSticker(new Color(0.88f, 0.16f, 0.28f), new Color(1.00f, 0.52f, 0.54f), DrawSosHelp);
		Cache["skull_danger"] = BuildSticker(new Color(0.16f, 0.16f, 0.20f), new Color(0.92f, 0.26f, 0.28f), DrawSkullDanger);
	}

	private static ImageTexture BuildSticker(Color bgBottom, Color bgTop, Action<Image> drawFg)
	{
		const int sz = 64;
		var img = Image.CreateEmpty(sz, sz, false, Image.Format.Rgba8);
		float cx = 31.5f, cy = 31.5f, rOuter = 29.5f, rInner = 26.5f;

		for (int y = 0; y < sz; y++)
		{
			for (int x = 0; x < sz; x++)
			{
				float dx = x - cx, dy = y - cy;
				float d = MathF.Sqrt(dx * dx + dy * dy);
				if (d > rOuter + 1f)
				{
					img.SetPixel(x, y, new Color(0, 0, 0, 0));
					continue;
				}

				float aa = Math.Clamp(rOuter + 0.5f - d, 0f, 1f);
				if (d > rInner)
				{
					// 精致亮白/浅金外描边，在深浅 3D 背景上都清晰弹眼
					img.SetPixel(x, y, new Color(0.98f, 0.98f, 1.0f, aa * 0.95f));
				}
				else
				{
					float grad = Math.Clamp(1f - y / (float)sz, 0f, 1f);
					Color c = bgBottom.Lerp(bgTop, grad * 0.85f);
					// 顶部柔和高光
					float gloss = MathF.Max(0f, 1f - MathF.Sqrt((x - 24f) * (x - 24f) + (y - 16f) * (y - 16f)) / 18f);
					c = c.Lerp(Colors.White, gloss * 0.25f);
					img.SetPixel(x, y, new Color(c.R, c.G, c.B, 0.98f));
				}
			}
		}

		drawFg(img);
		return ImageTexture.CreateFromImage(img);
	}

	private static void DrawFirePanic(Image img)
	{
		// 惊恐大白眼 + 张大惊叫嘴 + 头顶烈焰高光
		FillCircle(img, 23, 27, 6.2f, Colors.White);
		FillCircle(img, 41, 27, 6.2f, Colors.White);
		FillCircle(img, 23, 27, 2.5f, new Color(0.10f, 0.10f, 0.14f));
		FillCircle(img, 41, 27, 2.5f, new Color(0.10f, 0.10f, 0.14f));
		FillEllipse(img, 32, 43, 7.5f, 9.5f, new Color(0.18f, 0.05f, 0.06f));
		FillEllipse(img, 32, 47, 4.5f, 3.2f, new Color(0.96f, 0.36f, 0.42f));
		FillCircle(img, 32, 13, 4.5f, new Color(1.0f, 0.96f, 0.65f));
	}

	private static void DrawSaluteRally(Image img)
	{
		// 坚定笑眼 + 居中闪耀金星/向上集结箭头
		FillRect(img, 27, 26, 10, 22, Colors.White);
		for (int i = 0; i < 16; i++)
			FillRect(img, 32 - i, 14 + i, i * 2 + 1, 2, new Color(1.0f, 0.94f, 0.45f));
		FillCircle(img, 32, 50, 3.5f, new Color(1.0f, 0.94f, 0.45f));
	}

	private static void DrawSkepticEye(Image img)
	{
		// 一高一低挑眉 + 偏视怀疑眼 + 抿嘴
		DrawThickLine(img, 16, 21, 27, 20, 2.5f, new Color(0.12f, 0.10f, 0.20f));
		DrawThickLine(img, 36, 17, 47, 22, 2.5f, new Color(0.12f, 0.10f, 0.20f));
		FillCircle(img, 22, 29, 5.2f, Colors.White);
		FillCircle(img, 42, 29, 5.2f, Colors.White);
		FillCircle(img, 25, 29, 2.6f, new Color(0.12f, 0.10f, 0.20f));
		FillCircle(img, 45, 29, 2.6f, new Color(0.12f, 0.10f, 0.20f));
		DrawThickLine(img, 24, 44, 41, 41, 3.0f, new Color(0.14f, 0.10f, 0.22f));
	}

	private static void DrawAngryFight(Image img)
	{
		// 倒八字怒眉 + 怒视眼 + 咬牙怒吼 + 右上角十字怒筋
		DrawThickLine(img, 16, 20, 28, 26, 3.2f, new Color(0.14f, 0.04f, 0.05f));
		DrawThickLine(img, 48, 20, 36, 26, 3.2f, new Color(0.14f, 0.04f, 0.05f));
		FillCircle(img, 23, 30, 4.2f, Colors.White);
		FillCircle(img, 41, 30, 4.2f, Colors.White);
		FillCircle(img, 23, 30, 2.0f, new Color(0.12f, 0.03f, 0.04f));
		FillCircle(img, 41, 30, 2.0f, new Color(0.12f, 0.03f, 0.04f));
		FillRect(img, 22, 40, 20, 9, Colors.White);
		DrawThickLine(img, 22, 44, 42, 44, 1.5f, new Color(0.20f, 0.05f, 0.06f));
		// 怒筋
		DrawThickLine(img, 45, 13, 50, 18, 2.2f, new Color(1.0f, 0.92f, 0.45f));
		DrawThickLine(img, 50, 13, 45, 18, 2.2f, new Color(1.0f, 0.92f, 0.45f));
	}

	private static void DrawCraftIdea(Image img)
	{
		// 闪亮创意电灯泡 + 四周灵感射线
		FillCircle(img, 32, 26, 12.0f, Colors.White);
		FillCircle(img, 32, 26, 8.2f, new Color(1.0f, 0.95f, 0.55f));
		FillRect(img, 26, 37, 12, 8, new Color(0.35f, 0.38f, 0.44f));
		FillRect(img, 28, 46, 8, 4, new Color(0.22f, 0.25f, 0.30f));
		DrawThickLine(img, 32, 8, 32, 12, 2.2f, Colors.White);
		DrawThickLine(img, 14, 16, 18, 19, 2.2f, Colors.White);
		DrawThickLine(img, 50, 16, 46, 19, 2.2f, Colors.White);
		DrawThickLine(img, 12, 28, 16, 28, 2.2f, Colors.White);
		DrawThickLine(img, 52, 28, 48, 28, 2.2f, Colors.White);
	}

	private static void DrawMedicHeart(Image img)
	{
		// 急救白底圆 + 醒目医疗红十字
		FillCircle(img, 32, 32, 18f, Colors.White);
		FillRect(img, 27, 18, 10, 28, new Color(0.92f, 0.16f, 0.24f));
		FillRect(img, 18, 27, 28, 10, new Color(0.92f, 0.16f, 0.24f));
	}

	private static void DrawHungryCry(Image img)
	{
		// 双行委屈大泪瀑 + 眯眼扁嘴
		FillRect(img, 19, 28, 6, 22, new Color(0.75f, 0.94f, 1.0f));
		FillRect(img, 39, 28, 6, 22, new Color(0.75f, 0.94f, 1.0f));
		DrawThickLine(img, 16, 26, 27, 26, 3.0f, new Color(0.10f, 0.14f, 0.26f));
		DrawThickLine(img, 37, 26, 48, 26, 3.0f, new Color(0.10f, 0.14f, 0.26f));
		FillEllipse(img, 32, 43, 7f, 5f, new Color(0.16f, 0.14f, 0.26f));
	}

	private static void DrawAllyShake(Image img)
	{
		// 两个相扣互济同盟环 + 中心金星
		DrawRing(img, 24, 32, 11.5f, 3.6f, Colors.White);
		DrawRing(img, 40, 32, 11.5f, 3.6f, new Color(1.0f, 0.92f, 0.42f));
		FillCircle(img, 32, 32, 4.2f, Colors.White);
	}

	private static void DrawKnifeBetray(Image img)
	{
		// 银色锋刃 + 邪魅冷笑弧线
		DrawThickLine(img, 18, 44, 46, 16, 4.2f, new Color(0.92f, 0.96f, 1.0f));
		DrawThickLine(img, 18, 34, 30, 46, 3.2f, new Color(0.98f, 0.72f, 0.22f));
		FillCircle(img, 46, 16, 3.0f, new Color(1.0f, 0.28f, 0.36f));
	}

	private static void DrawCarGo(Image img)
	{
		// 冲刺小车侧面 + 尾迹速度线
		FillRect(img, 16, 30, 32, 12, Colors.White);
		FillRect(img, 22, 22, 18, 9, new Color(0.78f, 0.95f, 1.0f));
		FillCircle(img, 23, 43, 5.2f, new Color(0.14f, 0.16f, 0.20f));
		FillCircle(img, 41, 43, 5.2f, new Color(0.14f, 0.16f, 0.20f));
		DrawThickLine(img, 10, 33, 15, 33, 2.2f, new Color(1.0f, 0.96f, 0.65f));
		DrawThickLine(img, 12, 39, 16, 39, 2.2f, new Color(1.0f, 0.96f, 0.65f));
	}

	private static void DrawSosHelp(Image img)
	{
		// 巨大白色感叹号 + 警示环
		DrawRing(img, 32, 32, 20f, 3.0f, Colors.White);
		FillRect(img, 28, 16, 8, 20, Colors.White);
		FillCircle(img, 32, 44, 4.5f, Colors.White);
	}

	private static void DrawSkullDanger(Image img)
	{
		// 经典高对比白色警示骷髅
		FillCircle(img, 32, 27, 13.5f, Colors.White);
		FillRect(img, 23, 35, 18, 11, Colors.White);
		FillCircle(img, 26, 27, 4.0f, new Color(0.12f, 0.12f, 0.16f));
		FillCircle(img, 38, 27, 4.0f, new Color(0.12f, 0.12f, 0.16f));
		FillRect(img, 26, 40, 2, 6, new Color(0.16f, 0.16f, 0.20f));
		FillRect(img, 31, 40, 2, 6, new Color(0.16f, 0.16f, 0.20f));
		FillRect(img, 36, 40, 2, 6, new Color(0.16f, 0.16f, 0.20f));
	}

	private static void FillCircle(Image img, float cx, float cy, float r, Color col)
	{
		int minX = Math.Max(0, (int)MathF.Floor(cx - r - 1));
		int maxX = Math.Min(63, (int)MathF.Ceiling(cx + r + 1));
		int minY = Math.Max(0, (int)MathF.Floor(cy - r - 1));
		int maxY = Math.Min(63, (int)MathF.Ceiling(cy + r + 1));
		for (int y = minY; y <= maxY; y++)
			for (int x = minX; x <= maxX; x++)
			{
				float d = MathF.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
				if (d <= r) img.SetPixel(x, y, col);
			}
	}

	private static void FillEllipse(Image img, float cx, float cy, float rx, float ry, Color col)
	{
		int minX = Math.Max(0, (int)MathF.Floor(cx - rx - 1));
		int maxX = Math.Min(63, (int)MathF.Ceiling(cx + rx + 1));
		int minY = Math.Max(0, (int)MathF.Floor(cy - ry - 1));
		int maxY = Math.Min(63, (int)MathF.Ceiling(cy + ry + 1));
		for (int y = minY; y <= maxY; y++)
			for (int x = minX; x <= maxX; x++)
			{
				float nx = (x - cx) / rx, ny = (y - cy) / ry;
				if (nx * nx + ny * ny <= 1f) img.SetPixel(x, y, col);
			}
	}

	private static void DrawRing(Image img, float cx, float cy, float r, float thickness, Color col)
	{
		float rIn = MathF.Max(0f, r - thickness * 0.5f);
		float rOut = r + thickness * 0.5f;
		int minX = Math.Max(0, (int)MathF.Floor(cx - rOut - 1));
		int maxX = Math.Min(63, (int)MathF.Ceiling(cx + rOut + 1));
		int minY = Math.Max(0, (int)MathF.Floor(cy - rOut - 1));
		int maxY = Math.Min(63, (int)MathF.Ceiling(cy + rOut + 1));
		for (int y = minY; y <= maxY; y++)
			for (int x = minX; x <= maxX; x++)
			{
				float d = MathF.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
				if (d >= rIn && d <= rOut) img.SetPixel(x, y, col);
			}
	}

	private static void FillRect(Image img, int rx, int ry, int rw, int rh, Color col)
	{
		int x0 = Math.Clamp(rx, 0, 63), x1 = Math.Clamp(rx + rw - 1, 0, 63);
		int y0 = Math.Clamp(ry, 0, 63), y1 = Math.Clamp(ry + rh - 1, 0, 63);
		for (int y = y0; y <= y1; y++)
			for (int x = x0; x <= x1; x++)
				img.SetPixel(x, y, col);
	}

	private static void DrawThickLine(Image img, float x0, float y0, float x1, float y1, float radius, Color col)
	{
		int steps = Math.Max(8, (int)MathF.Ceiling(MathF.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0)) * 2f));
		for (int i = 0; i <= steps; i++)
		{
			float t = (float)i / steps;
			FillCircle(img, x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, radius * 0.5f, col);
		}
	}
}
