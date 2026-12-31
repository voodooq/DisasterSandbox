using System;
using Godot;

namespace Engine.Presentation;

/// <summary>
/// 方案 B 零汉字 / 零 Emoji 纯图形 96×96 状态微标纹理生成器（纯 C# 内存绘制 ImageTexture）：
/// - 零外部 PNG 依赖，免重导 .pck，Ubuntu Xvfb + llvmpipe 下 100% 零豆腐块/乱码；
/// - 仅在建筑异常或高光时刻按需显隐（全城同屏上限 <= 3 个）。
/// </summary>
public static class StoryBuildingIcons
{
	private const int Size = 96;

	public static ImageTexture CreatePowerOutageIcon()
	{
		var img = CreateBadgeBase(new Color(0.76f, 0.14f, 0.16f, 0.96f), new Color(1.0f, 0.86f, 0.86f, 0.98f));
		// 白色折线闪电
		FillPolygonThickLine(img, new Vector2(54, 18), new Vector2(36, 50), 5.5f, Colors.White);
		FillPolygonThickLine(img, new Vector2(36, 50), new Vector2(56, 48), 5.5f, Colors.White);
		FillPolygonThickLine(img, new Vector2(56, 48), new Vector2(40, 78), 5.5f, Colors.White);
		// 红色描边白色斜杠禁止
		FillPolygonThickLine(img, new Vector2(22, 22), new Vector2(74, 74), 5.0f, new Color(1.0f, 0.94f, 0.28f));
		return ImageTexture.CreateFromImage(img);
	}

	public static ImageTexture CreatePharmacyDepletedIcon()
	{
		var img = CreateBadgeBase(new Color(0.72f, 0.16f, 0.22f, 0.96f), new Color(1.0f, 0.85f, 0.88f, 0.98f));
		// 居中横斜双色胶囊
		FillCapsule(img, new Vector2(30, 62), new Vector2(48, 46), 11f, Colors.White);
		FillCapsule(img, new Vector2(48, 46), new Vector2(66, 30), 11f, new Color(0.32f, 0.92f, 0.68f));
		// 禁止斜杠
		FillPolygonThickLine(img, new Vector2(20, 20), new Vector2(76, 76), 5.0f, new Color(1.0f, 0.30f, 0.30f));
		FillPolygonThickLine(img, new Vector2(20, 20), new Vector2(76, 76), 2.8f, Colors.White);
		return ImageTexture.CreateFromImage(img);
	}

	public static ImageTexture CreateSupermarketDepletedIcon()
	{
		var img = CreateBadgeBase(new Color(0.76f, 0.30f, 0.10f, 0.96f), new Color(1.0f, 0.90f, 0.66f, 0.98f));
		// 购物袋袋身 + 提手弧
		FillRect(img, 28, 36, 40, 36, new Color(1.0f, 0.86f, 0.32f));
		DrawCircleArc(img, new Vector2(48, 36), 11f, 3.6f, MathF.PI, MathF.Tau, Colors.White);
		// 禁止斜杠
		FillPolygonThickLine(img, new Vector2(20, 20), new Vector2(76, 76), 5.0f, new Color(0.92f, 0.14f, 0.16f));
		FillPolygonThickLine(img, new Vector2(20, 20), new Vector2(76, 76), 2.6f, Colors.White);
		return ImageTexture.CreateFromImage(img);
	}

	public static ImageTexture CreateWorkshopCraftIcon()
	{
		var img = CreateBadgeBase(new Color(0.86f, 0.44f, 0.08f, 0.96f), new Color(1.0f, 0.90f, 0.56f, 0.98f));
		// 橙底白色八齿齿轮
		Vector2 c = new(48, 42);
		for (int t = 0; t < 8; t++)
		{
			float a = t * (MathF.Tau / 8f);
			Vector2 p1 = c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * 12f;
			Vector2 p2 = c + new Vector2(MathF.Cos(a), MathF.Sin(a)) * 22f;
			FillPolygonThickLine(img, p1, p2, 6.2f, Colors.White);
		}
		DrawCircleArc(img, c, 14f, 5.2f, 0f, MathF.Tau, Colors.White);
		// 底部纯图形亮金进度条（无文字）
		FillRect(img, 20, 71, 56, 9, new Color(0.20f, 0.12f, 0.04f, 0.9f));
		FillRect(img, 22, 73, 44, 5, new Color(1.0f, 0.92f, 0.36f, 1.0f));
		return ImageTexture.CreateFromImage(img);
	}

	public static ImageTexture CreateRadarLockedIcon()
	{
		var img = CreateBadgeBase(new Color(0.06f, 0.48f, 0.62f, 0.96f), new Color(0.56f, 0.96f, 1.0f, 0.98f));
		Vector2 c = new(48, 48);
		DrawCircleArc(img, c, 28f, 3.6f, 0f, MathF.Tau, new Color(0.72f, 0.98f, 1.0f));
		DrawCircleArc(img, c, 17f, 3.6f, 0f, MathF.Tau, new Color(0.92f, 1.0f, 1.0f));
		FillCircle(img, c, 6.5f, new Color(1.0f, 0.88f, 0.28f));
		// 扫描指针
		FillPolygonThickLine(img, c, new Vector2(68, 28), 3.6f, new Color(1.0f, 0.88f, 0.28f));
		return ImageTexture.CreateFromImage(img);
	}

	private static Image CreateBadgeBase(Color fill, Color rim)
	{
		var img = Image.CreateEmpty(Size, Size, false, Image.Format.Rgba8);
		img.Fill(new Color(0f, 0f, 0f, 0f));
		Vector2 c = new(Size * 0.5f, Size * 0.5f);
		for (int y = 0; y < Size; y++)
		{
			for (int x = 0; x < Size; x++)
			{
				float d = new Vector2(x + 0.5f, y + 0.5f).DistanceTo(c);
				if (d <= 44f)
					img.SetPixel(x, y, d >= 39.5f ? rim : fill);
			}
		}
		return img;
	}

	private static void FillRect(Image img, int rx, int ry, int rw, int rh, Color col)
	{
		int x0 = Math.Max(0, rx);
		int y0 = Math.Max(0, ry);
		int x1 = Math.Min(Size - 1, rx + rw);
		int y1 = Math.Min(Size - 1, ry + rh);
		for (int y = y0; y <= y1; y++)
			for (int x = x0; x <= x1; x++)
				img.SetPixel(x, y, col);
	}

	private static void FillCircle(Image img, Vector2 center, float r, Color col)
	{
		float r2 = r * r;
		for (int y = Math.Max(0, (int)(center.Y - r - 1)); y <= Math.Min(Size - 1, (int)(center.Y + r + 1)); y++)
			for (int x = Math.Max(0, (int)(center.X - r - 1)); x <= Math.Min(Size - 1, (int)(center.X + r + 1)); x++)
				if (new Vector2(x + 0.5f, y + 0.5f).DistanceSquaredTo(center) <= r2)
					img.SetPixel(x, y, col);
	}

	private static void FillCapsule(Image img, Vector2 a, Vector2 b, float r, Color col)
	{
		FillPolygonThickLine(img, a, b, r * 2f, col);
	}

	private static void DrawCircleArc(Image img, Vector2 center, float radius, float thickness, float startAngle, float endAngle, Color col)
	{
		int steps = 48;
		float step = (endAngle - startAngle) / steps;
		for (int i = 0; i < steps; i++)
		{
			float a0 = startAngle + i * step;
			float a1 = a0 + step;
			Vector2 p0 = center + new Vector2(MathF.Cos(a0), MathF.Sin(a0)) * radius;
			Vector2 p1 = center + new Vector2(MathF.Cos(a1), MathF.Sin(a1)) * radius;
			FillPolygonThickLine(img, p0, p1, thickness, col);
		}
	}

	private static void FillPolygonThickLine(Image img, Vector2 a, Vector2 b, float width, Color col)
	{
		float r = width * 0.5f;
		float r2 = r * r;
		int minX = Math.Max(0, (int)(MathF.Min(a.X, b.X) - r - 1));
		int maxX = Math.Min(Size - 1, (int)(MathF.Max(a.X, b.X) + r + 1));
		int minY = Math.Max(0, (int)(MathF.Min(a.Y, b.Y) - r - 1));
		int maxY = Math.Min(Size - 1, (int)(MathF.Max(a.Y, b.Y) + r + 1));
		Vector2 ab = b - a;
		float len2 = ab.LengthSquared();

		for (int y = minY; y <= maxY; y++)
		{
			for (int x = minX; x <= maxX; x++)
			{
				Vector2 p = new(x + 0.5f, y + 0.5f);
				float t = len2 < 0.001f ? 0f : Math.Clamp((p - a).Dot(ab) / len2, 0f, 1f);
				Vector2 proj = a + ab * t;
				if (p.DistanceSquaredTo(proj) <= r2)
					img.SetPixel(x, y, col);
			}
		}
	}
}
