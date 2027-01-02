using System;
using System.Collections.Generic;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Broadcast;
using Godot;

namespace Engine.Presentation.UI;

/// <summary>
/// 右侧精致 NPC 圆形头像状态栏 + 三层同心弧形状态环 + 皇冠(KOL)/笑面虎面具(内奸)矢量角标 + 左侧弹出不重复对话气泡：
/// - 外环：血量 Health（绿 → 黄 → 红）
/// - 中环：粮食储备 SuppliesDays / 5.0（暖琥珀 → 缺粮亮橙红）
/// - 内环：恐惧值 Panic（冰青 → 紫 → 洋红）
/// - 左上角金色皇冠 = 正式在任 KOL；右上角笑面虎面具 = 内奸（仅透视/天眼/已暴露时显示，绝不剧透！）
/// - 右侧对话气泡严格去重（14s 窗口），最多 3 条带尖角指向说话者，彻底消除画面大文本框遮挡！
/// </summary>
public sealed partial class NpcAvatarStripController
{
	private sealed class AvatarBubbleEntry
	{
		public int NpcId;
		public string SpeakerName = string.Empty;
		public string Occupation = string.Empty;
		public bool IsKol;
		public bool IsPovCoStar;
		public string Text = string.Empty;
		public float RemainingSec;
		public float TotalDurationSec;
	}

	private sealed partial class AvatarCell : Control
	{
		public int NpcId = -1;
		public string ShortName = string.Empty;
		public Color SkinColor = new(0.93f, 0.78f, 0.65f);
		public Color HairColor = new(0.14f, 0.12f, 0.12f);
		public Color TopColor = new(0.26f, 0.48f, 0.74f);
		public float HealthRatio = 1f;
		public float FoodRatio = 1f;
		public float PanicRatio;
		public bool IsAlive = true;
		public bool IsEscaped;
		public bool IsZombie;
		public bool IsKol;
		public bool ShowSaboteurMask;
		public AgentRole Role = AgentRole.Civilian;
		public bool HasTool;
		public byte ToolKind; // 0=通用/加油, 1=医疗, 2=灭火, 3=武装, 4=防爆
		public byte DeviceKind; // 0=无, 1=直升机, 2=防空洞, 3=车辆, 4=现场任务装置
		public NpcTaskKind ActiveTaskKind = NpcTaskKind.None;
		public bool IsSelected;
		public bool IsSpeaking;
		public bool IsExpelled;
		public bool IsTorchBearer;
		public const float BaseCellSize = 52.0f;
		public float PulsePhase;
		public Action<int>? OnClicked;
		private float _drawScale = 1.0f;

		public AvatarCell()
		{
			ApplyCellSize(BaseCellSize);
			MouseFilter = MouseFilterEnum.Stop;
			MouseDefaultCursorShape = CursorShape.PointingHand;
		}

		public void ApplyCellSize(float cellSize)
		{
			float s = Math.Clamp(cellSize, 30f, BaseCellSize);
			CustomMinimumSize = new Vector2(s, s);
			Size = new Vector2(s, s);
			_drawScale = s / BaseCellSize;
		}

		public override void _GuiInput(InputEvent @event)
		{
			if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left && NpcId >= 0)
			{
				OnClicked?.Invoke(NpcId);
				AcceptEvent();
			}
		}

		private static readonly StyleBoxFlat NamePillStyle = new()
		{
			BgColor = new Color(0.03f, 0.05f, 0.08f, 0.86f),
			CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4,
			CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4
		};

		private static Color ToGrayscale(Color c, float scale = 1f, float alpha = 1f)
		{
			float lum = Math.Clamp((c.R * 0.299f + c.G * 0.587f + c.B * 0.114f) * scale, 0f, 1f);
			return new Color(lum, lum, lum, alpha);
		}

		public override void _Draw()
		{
			float s = _drawScale;
			DrawSetTransform(Vector2.Zero, 0f, new Vector2(s, s));
			Vector2 c = new(BaseCellSize * 0.5f, 22.0f);
			float alpha = IsAlive ? (IsEscaped ? 0.65f : 1.0f) : 0.78f;

			// 选中/说话脉冲外发光环（阵亡后不再亮起说话金光，仅在被点击选中时显示柔和灰环）
			if (IsSelected || (IsSpeaking && IsAlive))
			{
				float glow = 0.45f + 0.35f * Mathf.Sin(PulsePhase * 5.0f);
				Color haloCol = !IsAlive
					? new Color(0.68f, 0.72f, 0.78f, 0.62f)
					: (IsSpeaking
						? new Color(1.0f, 0.84f, 0.28f, glow)
						: new Color(0.26f, 0.90f, 1.0f, glow));
				DrawArc(c, 21.8f, 0f, Mathf.Tau, 32, haloCol, 2.0f, true);
			}

			// 现役火种主角醒目金橙双层边框（即使未被鼠标选中也一眼在头像墙里认出）
			if (IsTorchBearer && IsAlive)
			{
				float emberGlow = 0.72f + 0.26f * Mathf.Sin(PulsePhase * 4.2f);
				DrawArc(c, 22.8f, 0f, Mathf.Tau, 32, new Color(1.0f, 0.56f, 0.12f, emberGlow), 2.3f, true);
				DrawArc(c, 20.9f, 0f, Mathf.Tau, 32, new Color(1.0f, 0.84f, 0.28f, 0.92f), 1.4f, true);
			}

			// 深色玻璃底圆（阵亡时整体压暗灰化，与存活市民一眼区分）
			DrawCircle(c, 20.4f, IsAlive
				? new Color(0.04f, 0.07f, 0.12f, 0.86f * alpha)
				: new Color(0.11f, 0.12f, 0.14f, 0.90f));

			// 三层同心状态环（12 点钟方向顺时针起绘；阵亡时全部灰掉，不再绘制彩色血量/口粮/恐惧进度弧）
			const float startAng = -Mathf.Pi * 0.5f;
			Color trackCol = IsAlive
				? new(0.22f, 0.28f, 0.38f, 0.55f * alpha)
				: new(0.30f, 0.31f, 0.34f, 0.75f);

			// 1) 外环：血量 (Health)
			DrawArc(c, 19.6f, 0f, Mathf.Tau, 32, trackCol, 2.3f, true);
			if (IsAlive && HealthRatio > 0.01f)
			{
				Color hpCol = HealthRatio > 0.6f
					? new Color(0.22f, 0.92f, 0.56f, alpha)
					: (HealthRatio > 0.3f ? new Color(1.0f, 0.78f, 0.22f, alpha) : new Color(1.0f, 0.26f, 0.26f, alpha));
				DrawArc(c, 19.6f, startAng, startAng + Mathf.Tau * HealthRatio, 32, hpCol, 2.3f, true);
			}

			// 2) 中环：粮食储备 (SuppliesDays / 5.0)
			DrawArc(c, 16.5f, 0f, Mathf.Tau, 28, trackCol, 2.0f, true);
			if (IsAlive && FoodRatio > 0.01f)
			{
				Color foodCol = FoodRatio > 0.35f
					? new Color(0.98f, 0.72f, 0.24f, alpha)
					: new Color(1.0f, 0.38f, 0.14f, alpha);
				DrawArc(c, 16.5f, startAng, startAng + Mathf.Tau * FoodRatio, 28, foodCol, 2.0f, true);
			}

			// 3) 内环：恐惧值 (Panic)
			DrawArc(c, 13.7f, 0f, Mathf.Tau, 24, trackCol, 1.7f, true);
			if (IsAlive && PanicRatio > 0.01f)
			{
				Color panicCol = PanicRatio < 0.4f
					? new Color(0.32f, 0.80f, 0.98f, alpha)
					: (PanicRatio < 0.75f ? new Color(0.76f, 0.42f, 0.98f, alpha) : new Color(1.0f, 0.22f, 0.58f, alpha));
				DrawArc(c, 13.7f, startAng, startAng + Mathf.Tau * PanicRatio, 24, panicCol, 1.7f, true);
			}

			// 纯人头特写（阵亡时底色、肤色、发色全部转为单色冷灰）
			Color bgFill = !IsAlive ? new Color(0.16f, 0.17f, 0.19f, 0.92f) : TopColor.Darkened(0.55f);
			if (IsAlive) bgFill.A = 0.92f * alpha;
			DrawCircle(c, 11.4f, bgFill);

			Color skin = IsZombie ? SkinColor.Lerp(new Color(0.40f, 0.52f, 0.35f), 0.7f) : SkinColor;
			skin = IsAlive ? new Color(skin.R, skin.G, skin.B, alpha) : ToGrayscale(skin, 0.62f, 0.85f);

			Color hair = IsAlive ? new Color(HairColor.R, HairColor.G, HairColor.B, alpha) : ToGrayscale(HairColor, 0.55f, 0.85f);

			// 放大饱满圆润人头特写
			DrawCircle(c + new Vector2(0f, 0.8f), 7.8f, skin);
			// 贴合头顶的精致发型帽弧
			DrawArc(c + new Vector2(0f, -0.5f), 7.3f, Mathf.Pi * 1.04f, Mathf.Pi * 1.96f, 18, hair, 4.4f, true);
			// 简洁双眸与淡淡嘴角；阵亡时绘制柔和灰暗叉标
			if (IsAlive)
			{
				Color eyeCol = new(0.10f, 0.10f, 0.12f, alpha);
				DrawCircle(c + new Vector2(-2.7f, 0.8f), 1.15f, eyeCol);
				DrawCircle(c + new Vector2(2.7f, 0.8f), 1.15f, eyeCol);
				DrawArc(c + new Vector2(0f, 2.2f), 2.5f, Mathf.Pi * 0.22f, Mathf.Pi * 0.78f, 8, new Color(0.28f, 0.16f, 0.14f, 0.65f * alpha), 1.0f, true);
			}
			else
			{
				Color deadCol = new(0.70f, 0.32f, 0.34f, 0.78f);
				DrawLine(c + new Vector2(-6.2f, -6.2f), c + new Vector2(6.2f, 6.2f), deadCol, 1.7f, true);
				DrawLine(c + new Vector2(6.2f, -6.2f), c + new Vector2(-6.2f, 6.2f), deadCol, 1.7f, true);
			}

			// 右上角：身份角标（优先级：显露内奸恶魔角徽章 > KOL 金冠 > 职业微徽章；若内奸兼 KOL 则左上叠加小金冠角）
			Vector2 topRight = c + new Vector2(14.4f, -13.6f);
			if (ShowSaboteurMask)
			{
				DrawSaboteurHornBadge(topRight, desaturated: !IsAlive);
				if (IsKol && IsAlive)
					DrawMiniCrownTip(topRight + new Vector2(-5.2f, -7.2f));
			}
			else if (IsKol && IsAlive)
			{
				DrawCrownBadge(topRight);
			}
			else if (Role != AgentRole.Civilian)
			{
				DrawRoleBadge(topRight, Role, desaturated: !IsAlive);
			}

			// 左上角：手持/自制工具角标（仅携带有效耐久工具时显示，阵亡同步去色灰化）
			if (HasTool)
				DrawToolBadge(c + new Vector2(-14.4f, -13.6f), ToolKind, desaturated: !IsAlive);

			// 左下角：装置/载具/掩体/现场作业装置角标（落在三环左下方、姓名条上方，绝不遮挡文字）
			if (DeviceKind != 0)
				DrawDeviceBadge(c + new Vector2(-14.4f, 10.6f), DeviceKind, ActiveTaskKind, desaturated: !IsAlive);

			// 恢复原生像素缩放绘制高对比姓名底条与纯白锐利文字（确保 720p + H.264 压缩下依然一眼可读）
			DrawSetTransform(Vector2.Zero, 0f, Vector2.One);
			if (ThemeDB.FallbackFont != null && !string.IsNullOrEmpty(ShortName))
			{
				int fontSize = Math.Clamp((int)MathF.Round(12f * s), 10, 12);
				float pillH = fontSize + 3.0f;
				float pillY = Size.Y - pillH;
				DrawStyleBox(NamePillStyle, new Rect2(1f, pillY, MathF.Max(12f, Size.X - 2f), pillH));

				Vector2 textPos = new(0f, Size.Y - 2.5f);
				Color nameCol = !IsAlive
					? new Color(0.66f, 0.68f, 0.72f, 0.90f)
					: (IsSelected ? new Color(0.62f, 0.96f, 1.0f, 1f) : new Color(0.98f, 0.99f, 1.0f, 0.98f));
				DrawStringOutline(ThemeDB.FallbackFont, textPos, ShortName, HorizontalAlignment.Center, Size.X, fontSize, 2, new Color(0.01f, 0.02f, 0.04f, 0.95f));
				DrawString(ThemeDB.FallbackFont, textPos, ShortName, HorizontalAlignment.Center, Size.X, fontSize, nameCol);
			}
		}

		private void DrawCrownBadge(Vector2 p)
		{
			// 三尖金黄皇冠 + 深描边 + 底座红宝石
			Vector2[] pts =
			{
				p + new Vector2(-6.8f, 4.2f),
				p + new Vector2(-7.8f, -3.5f),
				p + new Vector2(-3.2f, 0.2f),
				p + new Vector2(0.0f, -5.8f),
				p + new Vector2(3.2f, 0.2f),
				p + new Vector2(7.8f, -3.5f),
				p + new Vector2(6.8f, 4.2f)
			};
			DrawColoredPolygon(pts, new Color(1.0f, 0.82f, 0.18f));
			DrawPolyline(pts, new Color(0.36f, 0.20f, 0.02f, 0.95f), 1.1f, true);
			DrawLine(pts[^1], pts[0], new Color(0.36f, 0.20f, 0.02f, 0.95f), 1.1f, true);
			DrawCircle(p + new Vector2(0f, 2.2f), 1.3f, new Color(0.92f, 0.18f, 0.20f));
		}

		private void DrawSaboteurHornBadge(Vector2 p, bool desaturated = false)
		{
			// 高对比醒目内奸徽章：绯红实底 + 锋利小恶魔双角剪影 + 纯白锐利邪眼 + 简洁上扬邪笑
			Color bodyCol = desaturated ? new Color(0.36f, 0.37f, 0.40f, 0.88f) : new Color(0.90f, 0.11f, 0.26f);
			Color hornCol = desaturated ? new Color(0.28f, 0.29f, 0.32f, 0.90f) : new Color(0.70f, 0.05f, 0.18f);
			Color rimCol = desaturated ? new Color(0.56f, 0.57f, 0.60f, 0.85f) : new Color(1.0f, 0.92f, 0.94f, 0.96f);
			Color eyeCol = desaturated ? new Color(0.84f, 0.84f, 0.86f, 0.88f) : new Color(1.0f, 0.98f, 0.88f);

			// 1) 顶部两只利落翘起的小恶魔尖角（独特外轮廓，与职业圆徽 0.1s 区分！）
			Vector2[] leftHorn = { p + new Vector2(-5.6f, -2.8f), p + new Vector2(-7.8f, -8.8f), p + new Vector2(-1.6f, -5.6f) };
			Vector2[] rightHorn = { p + new Vector2(5.6f, -2.8f), p + new Vector2(7.8f, -8.8f), p + new Vector2(1.6f, -5.6f) };
			DrawColoredPolygon(leftHorn, hornCol);
			DrawColoredPolygon(rightHorn, hornCol);
			DrawPolyline(leftHorn, rimCol, 1.0f, true);
			DrawPolyline(rightHorn, rimCol, 1.0f, true);

			// 2) 绯红主体圆面 + 亮白粗描边
			DrawCircle(p, 6.8f, bodyCol);
			DrawArc(p, 6.8f, 0f, Mathf.Tau, 20, rimCol, 1.35f, true);

			// 3) 纯白锐利斜三角邪眼（极简高对比，缩小到 49px 依然一眼辨识）
			Vector2[] leftEye = { p + new Vector2(-4.4f, -1.8f), p + new Vector2(-1.1f, -0.2f), p + new Vector2(-3.8f, 1.2f) };
			Vector2[] rightEye = { p + new Vector2(4.4f, -1.8f), p + new Vector2(1.1f, -0.2f), p + new Vector2(3.8f, 1.2f) };
			DrawColoredPolygon(leftEye, eyeCol);
			DrawColoredPolygon(rightEye, eyeCol);

			// 4) 简洁狡黠上扬白笑弧
			DrawArc(p + new Vector2(0f, 1.3f), 3.4f, Mathf.Pi * 0.16f, Mathf.Pi * 0.84f, 10, eyeCol, 1.55f, true);
		}

		private void DrawMiniCrownTip(Vector2 p)
		{
			Vector2[] pts =
			{
				p + new Vector2(-3.8f, 2.3f),
				p + new Vector2(-4.4f, -2.0f),
				p + new Vector2(-1.6f, 0.2f),
				p + new Vector2(0f, -3.2f),
				p + new Vector2(1.6f, 0.2f),
				p + new Vector2(4.4f, -2.0f),
				p + new Vector2(3.8f, 2.3f)
			};
			DrawColoredPolygon(pts, new Color(1.0f, 0.84f, 0.20f));
			DrawPolyline(pts, new Color(0.36f, 0.20f, 0.02f, 0.95f), 0.9f, true);
			DrawLine(pts[^1], pts[0], new Color(0.36f, 0.20f, 0.02f, 0.95f), 0.9f, true);
		}

		private void DrawRoleBadge(Vector2 p, AgentRole role, bool desaturated)
		{
			Color bg = role switch
			{
				AgentRole.Doctor          => new Color(0.95f, 0.97f, 0.99f),
				AgentRole.Police          => new Color(0.14f, 0.34f, 0.72f),
				AgentRole.Engineer        => new Color(0.92f, 0.62f, 0.16f),
				AgentRole.CommunityLeader => new Color(0.38f, 0.28f, 0.72f),
				_                         => new Color(0.35f, 0.40f, 0.48f)
			};
			if (desaturated) bg = ToGrayscale(bg, 0.60f, 0.82f);
			Color rim = desaturated ? new Color(0.38f, 0.40f, 0.42f, 0.85f) : new Color(0.06f, 0.08f, 0.14f, 0.95f);

			DrawCircle(p, 5.6f, bg);
			DrawArc(p, 5.6f, 0f, Mathf.Tau, 16, rim, 1.1f, true);

			Color ink = desaturated ? new Color(0.28f, 0.28f, 0.30f, 0.88f) : role switch
			{
				AgentRole.Doctor          => new Color(0.90f, 0.18f, 0.22f),
				AgentRole.Police          => new Color(1.0f, 0.84f, 0.26f),
				AgentRole.Engineer        => new Color(0.18f, 0.12f, 0.06f),
				_                         => new Color(1.0f, 0.88f, 0.34f)
			};

			switch (role)
			{
				case AgentRole.Doctor:
					DrawLine(p + new Vector2(-3.0f, 0f), p + new Vector2(3.0f, 0f), ink, 1.9f, true);
					DrawLine(p + new Vector2(0f, -3.0f), p + new Vector2(0f, 3.0f), ink, 1.9f, true);
					break;
				case AgentRole.Police:
					Vector2[] shield = { p + new Vector2(-2.6f, -2.5f), p + new Vector2(2.6f, -2.5f), p + new Vector2(2.4f, 0.8f), p + new Vector2(0f, 3.2f), p + new Vector2(-2.4f, 0.8f) };
					DrawColoredPolygon(shield, ink);
					break;
				case AgentRole.Engineer:
					DrawLine(p + new Vector2(-2.6f, 2.6f), p + new Vector2(2.6f, -2.6f), ink, 1.8f, true);
					DrawCircle(p + new Vector2(2.1f, -2.1f), 1.6f, ink);
					DrawCircle(p + new Vector2(2.1f, -2.1f), 0.7f, bg);
					break;
				case AgentRole.CommunityLeader:
					DrawCircle(p, 2.3f, ink);
					DrawLine(p + new Vector2(0f, -3.5f), p + new Vector2(0f, 3.5f), ink, 1.1f, true);
					DrawLine(p + new Vector2(-3.5f, 0f), p + new Vector2(3.5f, 0f), ink, 1.1f, true);
					break;
			}
		}

		private void DrawToolBadge(Vector2 p, byte toolKind, bool desaturated)
		{
			Color bg = toolKind switch
			{
				1 => new Color(0.16f, 0.76f, 0.70f), // 医疗防毒：青绿
				2 => new Color(0.96f, 0.46f, 0.14f), // 灭火阻燃：亮橙
				3 => new Color(0.88f, 0.24f, 0.28f), // 武装防卫：赤红
				4 => new Color(0.24f, 0.56f, 0.96f), // 防爆护盾：蔚蓝
				_ => new Color(0.94f, 0.74f, 0.18f)  // 工程/加油：琥珀黄
			};
			if (desaturated) bg = ToGrayscale(bg, 0.58f, 0.82f);
			Color rim = desaturated ? new Color(0.38f, 0.40f, 0.42f, 0.85f) : new Color(0.05f, 0.08f, 0.14f, 0.95f);
			Color fg = desaturated ? new Color(0.84f, 0.84f, 0.86f, 0.85f) : Colors.White;

			DrawCircle(p, 5.5f, bg);
			DrawArc(p, 5.5f, 0f, Mathf.Tau, 16, rim, 1.1f, true);

			switch (toolKind)
			{
				case 1: // 医疗十字
					DrawLine(p + new Vector2(-2.6f, 0f), p + new Vector2(2.6f, 0f), fg, 1.7f, true);
					DrawLine(p + new Vector2(0f, -2.6f), p + new Vector2(0f, 2.6f), fg, 1.7f, true);
					break;
				case 2: // 阻燃水滴
					Vector2[] drop = { p + new Vector2(0f, -3.2f), p + new Vector2(2.5f, 0.8f), p + new Vector2(0f, 3.0f), p + new Vector2(-2.5f, 0.8f) };
					DrawColoredPolygon(drop, fg);
					break;
				case 3: // 防卫斜刃
					DrawLine(p + new Vector2(-2.7f, 2.7f), p + new Vector2(2.7f, -2.7f), fg, 1.8f, true);
					DrawLine(p + new Vector2(-2.2f, 0.3f), p + new Vector2(0.3f, 2.2f), fg, 1.2f, true);
					break;
				case 4: // 防爆盾牌
					Vector2[] sh = { p + new Vector2(-2.5f, -2.4f), p + new Vector2(2.5f, -2.4f), p + new Vector2(2.3f, 0.8f), p + new Vector2(0f, 3.1f), p + new Vector2(-2.3f, 0.8f) };
					DrawColoredPolygon(sh, fg);
					break;
				default: // 通用工程扳手
					DrawLine(p + new Vector2(-2.5f, 2.5f), p + new Vector2(2.2f, -2.2f), fg, 1.8f, true);
					DrawCircle(p + new Vector2(2.0f, -2.0f), 1.4f, fg);
					DrawCircle(p + new Vector2(2.0f, -2.0f), 0.6f, bg);
					break;
			}
		}

		private void DrawDeviceBadge(Vector2 p, byte deviceKind, NpcTaskKind taskKind, bool desaturated)
		{
			Color bg = deviceKind switch
			{
				1 => new Color(0.18f, 0.78f, 0.96f), // 直升机：亮青
				2 => new Color(0.20f, 0.68f, 0.56f), // 防空洞：翠青
				3 => new Color(0.28f, 0.58f, 0.94f), // 车辆：天蓝
				_ => taskKind switch
				{
					NpcTaskKind.Medical  => new Color(0.22f, 0.86f, 0.78f),
					NpcTaskKind.Research => new Color(0.32f, 0.74f, 0.98f),
					NpcTaskKind.Repair   => new Color(0.96f, 0.72f, 0.18f),
					NpcTaskKind.Supply   => new Color(0.28f, 0.82f, 0.42f),
					NpcTaskKind.Command  => new Color(0.98f, 0.84f, 0.28f),
					NpcTaskKind.Rescue   => new Color(0.98f, 0.52f, 0.18f),
					_                    => new Color(0.62f, 0.72f, 0.84f)
				}
			};
			if (desaturated) bg = ToGrayscale(bg, 0.56f, 0.80f);
			Color rim = desaturated ? new Color(0.38f, 0.40f, 0.42f, 0.85f) : new Color(0.05f, 0.08f, 0.14f, 0.95f);
			Color fg = desaturated ? new Color(0.84f, 0.84f, 0.86f, 0.85f) : Colors.White;

			DrawCircle(p, 5.2f, bg);
			DrawArc(p, 5.2f, 0f, Mathf.Tau, 16, rim, 1.05f, true);

			switch (deviceKind)
			{
				case 1: // 直升机旋翼
					DrawLine(p + new Vector2(-3.2f, -1.6f), p + new Vector2(3.2f, -1.6f), fg, 1.3f, true);
					DrawLine(p + new Vector2(0f, -1.6f), p + new Vector2(0f, 0.6f), fg, 1.2f, true);
					DrawCircle(p + new Vector2(0f, 1.2f), 1.9f, fg);
					break;
				case 2: // 掩体穹顶
					DrawArc(p + new Vector2(0f, 1.8f), 2.9f, Mathf.Pi, Mathf.Tau, 10, fg, 1.8f, true);
					DrawLine(p + new Vector2(-3.1f, 2.0f), p + new Vector2(3.1f, 2.0f), fg, 1.3f, true);
					break;
				case 3: // 迷你载具
					DrawRect(new Rect2(p + new Vector2(-2.9f, -0.4f), new Vector2(5.8f, 2.3f)), fg, true);
					DrawRect(new Rect2(p + new Vector2(-1.7f, -2.1f), new Vector2(3.4f, 1.8f)), fg, true);
					DrawCircle(p + new Vector2(-1.6f, 2.2f), 0.95f, rim);
					DrawCircle(p + new Vector2(1.6f, 2.2f), 0.95f, rim);
					break;
				default: // 现场任务仪表/齿轮点
					DrawArc(p, 2.4f, 0f, Mathf.Tau, 10, fg, 1.4f, true);
					DrawCircle(p, 0.9f, fg);
					break;
			}
		}
	}

	private const int HSep = 4;
	private const int VSep = 2;

	private readonly Control _root;
	private readonly GridContainer _grid;
	private readonly Control _bubbleLayer;
	private readonly Action<int> _onSelectNpc;

	private readonly List<AvatarCell> _cells = new(50);
	private readonly List<AvatarBubbleEntry> _bubbles = new(4);
	private readonly List<PanelContainer> _bubblePanels = new(3);
	private readonly List<StyleBoxFlat> _bubbleStyles = new(3);
	private readonly List<Label> _bubbleSpeakers = new(3);
	private readonly List<Label> _bubbleBodies = new(3);
	private readonly Dictionary<string, float> _dedupeMap = new(32, StringComparer.Ordinal);
	private readonly Dictionary<int, int> _npcIdToIndex = new(64);
	private float _clockSec;
	private int _activeCols = 2;
	private float _activeCellSize = AvatarCell.BaseCellSize;
	private bool _compact720;
	private int _lastLayoutCount = -1;
	private int _lastLayoutAvailH = -1;
	private bool _lastLayoutCompact;

	public bool Visible
	{
		get => _root.Visible;
		set => _root.Visible = value;
	}

	public NpcAvatarStripController(Control parent, Action<int> onSelectNpc)
	{
		_onSelectNpc = onSelectNpc;

		_root = new Control
		{
			Name = "NpcAvatarStripRoot",
			AnchorLeft = 1f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 1f,
			OffsetLeft = -390f, OffsetRight = -8f, OffsetTop = 14f, OffsetBottom = -10f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		parent.AddChild(_root);

		// 右侧自适应多列无滚动条头像网格（彻底移除 ScrollContainer，任何人数/分辨率下都绝不出现滚动条！）：
		// - 24 人：2 列 × 12 行（52px 原大）
		// - 50 人：1080p 自动 3 列 × 17 行（52px 零缩小一屏全显）；720p 自动 4 列 × 13 行（~51px 一屏全显）
		_grid = new GridContainer
		{
			AnchorLeft = 1f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 0f,
			OffsetLeft = -108f, OffsetRight = 0f, OffsetTop = 0f, OffsetBottom = 0f,
			Columns = 2,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_grid.AddThemeConstantOverride("h_separation", HSep);
		_grid.AddThemeConstantOverride("v_separation", VSep);
		_root.AddChild(_grid);

		// 紧贴头像网格左侧的对话气泡层（随自适应列宽动态左移，最多 3 条同时清晰展示）
		_bubbleLayer = new Control
		{
			AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 1f,
			OffsetLeft = 0f, OffsetRight = -122f, OffsetTop = 0f, OffsetBottom = 0f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_root.AddChild(_bubbleLayer);

		for (int i = 0; i < 3; i++)
		{
			var panel = new PanelContainer
			{
				Visible = false,
				CustomMinimumSize = new Vector2(180f, 0f),
				MouseFilter = Control.MouseFilterEnum.Ignore
			};
			var bStyle = new StyleBoxFlat
			{
				BgColor = new Color(0.04f, 0.06f, 0.11f, 0.90f),
				BorderColor = new Color(0.36f, 0.84f, 1.0f, 0.78f),
				BorderWidthLeft = 1, BorderWidthRight = 2, BorderWidthTop = 1, BorderWidthBottom = 1,
				CornerRadiusTopLeft = 12, CornerRadiusTopRight = 4,
				CornerRadiusBottomLeft = 12, CornerRadiusBottomRight = 12,
				ContentMarginLeft = 12, ContentMarginRight = 12, ContentMarginTop = 8, ContentMarginBottom = 8
			};
			panel.AddThemeStyleboxOverride("panel", bStyle);
			var vbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
			vbox.AddThemeConstantOverride("separation", 3);
			panel.AddChild(vbox);

			var spk = new Label { MouseFilter = Control.MouseFilterEnum.Ignore };
			spk.AddThemeFontSizeOverride("font_size", 13);
			spk.AddThemeColorOverride("font_color", new Color(0.60f, 0.92f, 1.0f));
			spk.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.06f, 0.92f));
			spk.AddThemeConstantOverride("outline_size", 2);
			vbox.AddChild(spk);

			var body = new Label
			{
				AutowrapMode = TextServer.AutowrapMode.WordSmart,
				CustomMinimumSize = new Vector2(226f, 0f),
				MouseFilter = Control.MouseFilterEnum.Ignore
			};
			body.AddThemeFontSizeOverride("font_size", 15);
			body.AddThemeColorOverride("font_color", new Color(0.99f, 0.99f, 1.0f));
			body.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.06f, 0.82f));
			body.AddThemeConstantOverride("outline_size", 1);
			vbox.AddChild(body);

			_bubbleLayer.AddChild(panel);
			_bubblePanels.Add(panel);
			_bubbleStyles.Add(bStyle);
			_bubbleSpeakers.Add(spk);
			_bubbleBodies.Add(body);
		}
	}

	public void Reset()
	{
		_bubbles.Clear();
		_dedupeMap.Clear();
		_clockSec = 0f;
		for (int i = 0; i < _bubblePanels.Count; i++)
			_bubblePanels[i].Visible = false;
	}

	/// <summary>
	/// 推送一条发言至右侧头像旁气泡流（内置 14s 去重，绝不重复刷屏！）
	/// </summary>
	public void PushSpeechBubble(int npcId, string npcName, string occupation, bool isKol, string speechText, bool isPovCoStar = false)
	{
		if (string.IsNullOrWhiteSpace(speechText)) return;
		string clean = speechText.Replace('\r', ' ').Replace('\n', ' ').Trim();
		if (clean.Length > 52) clean = clean[..51] + "…";

		string key = $"{npcId}:{SubtitleQueue.NormalizeSpeechKey(clean)}";
		if (_dedupeMap.TryGetValue(key, out float lastAt) && (_clockSec - lastAt) < SubtitleQueue.DedupeWindowSec)
			return;
		_dedupeMap[key] = _clockSec;

		// 如果同一人已有活跃气泡且内容高度一致直接跳过；若为新内容则替换旧气泡避免同人刷屏
		for (int i = _bubbles.Count - 1; i >= 0; i--)
		{
			if (_bubbles[i].NpcId == npcId)
			{
				if (string.Equals(SubtitleQueue.NormalizeSpeechKey(_bubbles[i].Text), SubtitleQueue.NormalizeSpeechKey(clean), StringComparison.Ordinal))
					return;
				_bubbles.RemoveAt(i);
			}
		}

		float hold = MathF.Max(4.5f, MathF.Min(9.0f, clean.Length * 0.20f + 2.4f));
		_bubbles.Insert(0, new AvatarBubbleEntry
		{
			NpcId = npcId,
			SpeakerName = npcName,
			Occupation = occupation,
			IsKol = isKol,
			IsPovCoStar = isPovCoStar,
			Text = clean,
			RemainingSec = hold,
			TotalDurationSec = hold
		});
		if (_bubbles.Count > 3)
			_bubbles.RemoveAt(_bubbles.Count - 1);
	}

	public void Tick(SimulationEngine engine, IReadOnlyList<AppearanceGene>? genes, int selectedNpcId, bool revealSaboteurs, float dtSec)
	{
		_clockSec += dtSec;

		// 1. 维护头像槽数量（与当前局人口严格对齐）
		var agents = engine.Agents;
		while (_cells.Count < agents.Count)
		{
			var cell = new AvatarCell { OnClicked = id => _onSelectNpc(id) };
			_grid.AddChild(cell);
			_cells.Add(cell);
		}
		for (int i = 0; i < _cells.Count; i++)
			_cells[i].Visible = i < agents.Count;

		// 1.5 根据实际可视高度与当前人口自适应切换列数与头像尺寸（彻底零滚动条！）
		float availH = _root.Size.Y > 120f ? _root.Size.Y : (_root.GetViewportRect().Size.Y - 24f);
		_compact720 = _root.GetViewportRect().Size.X <= 1400f;
		UpdateResponsiveGridLayout(agents.Count, availH);

		// 2. 更新活跃气泡倒计时
		var speakingSet = new HashSet<int>();
		for (int i = _bubbles.Count - 1; i >= 0; i--)
		{
			_bubbles[i].RemainingSec -= dtSec;
			if (_bubbles[i].RemainingSec <= 0f)
				_bubbles.RemoveAt(i);
			else
				speakingSet.Add(_bubbles[i].NpcId);
		}

		// 3. 刷新全部头像三环与皇冠/笑面虎面具
		_npcIdToIndex.Clear();
		for (int i = 0; i < agents.Count; i++)
		{
			var a = agents[i];
			_npcIdToIndex[a.Id] = i;
			var cell = _cells[i];
			cell.NpcId = a.Id;
			cell.ShortName = a.Name.Length > 3 ? a.Name[^3..] : a.Name;
			cell.HealthRatio = Math.Clamp(a.Health, 0f, 1f);
			cell.FoodRatio = Math.Clamp(a.SuppliesDays / 5.0f, 0f, 1f);
			cell.PanicRatio = Math.Clamp(a.Panic, 0f, 1f);
			cell.IsAlive = a.IsAlive;
			cell.IsEscaped = a.HasEscapedRegion;
			cell.IsZombie = a.IsZombie;
			cell.IsKol = a.IsKol;
			cell.Role = a.Role;
			cell.ShowSaboteurMask = a.IsSaboteur && (revealSaboteurs || a.IsExposedOrExpelled);

			// 左上角工具角标映射（仅在耐久 > 1% 时显示）
			bool hasTool = a.EquippedTool != null && a.EquippedTool.Durability > 0.01f;
			cell.HasTool = hasTool;
			cell.ToolKind = hasTool ? ResolveToolBadgeKind(a.EquippedTool!) : (byte)0;

			// 左下角装置/载具/掩体/现场作业装置角标映射
			cell.ActiveTaskKind = a.ActiveTaskKind;
			cell.DeviceKind = a.IsBoardedEvacAircraft ? (byte)1
				: (a.ShelteredInId.HasValue ? (byte)2
				: (a.VehicleId.HasValue ? (byte)3
				: ((a.VisualPose == NpcVisualPose.Working || a.TaskWorkAnimTimerSec > 0f) && a.ActiveTaskKind != NpcTaskKind.None ? (byte)4 : (byte)0)));

			string tipIdentity = cell.ShowSaboteurMask
				? (a.IsKol ? "内奸·KOL领袖" : "内奸(已显露)")
				: (a.IsKol ? "KOL领袖" : a.Occupation);
			string tipTool = hasTool ? $" | 工具:{a.EquippedTool!.Name}({a.EquippedTool.Durability * 100f:F0}%)" : string.Empty;
			string tipDevice = cell.DeviceKind switch
			{
				1 => " | 装置:应急直升机",
				2 => " | 装置:自建防空洞",
				3 => " | 装置:乘坐载具",
				4 => " | 装置:现场作业中",
				_ => string.Empty
			};
			cell.TooltipText = $"{a.Name} · {tipIdentity}{(a.IsAlive ? string.Empty : " [已阵亡]")}{tipTool}{tipDevice}";

			cell.IsSelected = a.Id == selectedNpcId;
			cell.IsSpeaking = a.IsAlive && speakingSet.Contains(a.Id);
			cell.IsExpelled = a.IsExposedOrExpelled;
			cell.IsTorchBearer = a.IsPovProtagonist && a.IsAlive;
			cell.PulsePhase = _clockSec;
			if (cell.IsTorchBearer)
				cell.TooltipText += $" | 第{Math.Max(1, a.TorchGeneration)}代火种主角";

			if (genes != null && i < genes.Count)
			{
				var g = genes[i];
				cell.SkinColor = GetSkinColor(g.SkinToneIndex);
				cell.HairColor = GetHairColor(g.HairColorIndex);
				cell.TopColor = GetTopColor(g.TopColorIndex);
			}
			cell.QueueRedraw();
		}

		// 4. 将气泡精准停靠在头像列左旁（底端留 >= 190px 避开底部居中字幕，防重叠自上而下排开）
		float usedBottomY = 0f;
		float maxH = MathF.Max(220f, _bubbleLayer.Size.Y - 196f);
		for (int i = 0; i < _bubblePanels.Count; i++)
		{
			var p = _bubblePanels[i];
			if (i >= _bubbles.Count)
			{
				p.Visible = false;
				continue;
			}

			var b = _bubbles[i];
			p.Visible = true;
			// 直接回应 POV 主角的对手戏气泡附加醒目暖橙微边框，让观众一眼分辨谁在和主角飙戏
			var st = _bubbleStyles[i];
			if (b.IsPovCoStar)
			{
				st.BorderColor = new Color(1.0f, 0.58f, 0.18f, 0.94f);
				st.BorderWidthLeft = 2;
				st.BorderWidthRight = 3;
				st.BorderWidthTop = 2;
				st.BorderWidthBottom = 2;
			}
			else
			{
				st.BorderColor = new Color(0.32f, 0.82f, 1.0f, 0.72f);
				st.BorderWidthLeft = 1;
				st.BorderWidthRight = 2;
				st.BorderWidthTop = 1;
				st.BorderWidthBottom = 1;
			}
			string prefix = b.IsPovCoStar ? "↩ " : (b.IsKol ? "★ " : string.Empty);
			_bubbleSpeakers[i].Text = $"{prefix}{b.SpeakerName} · {b.Occupation}";
			Color spkColor = b.IsPovCoStar
				? new Color(1.0f, 0.72f, 0.36f)
				: (b.IsKol ? new Color(1.0f, 0.84f, 0.30f) : new Color(0.46f, 0.88f, 1.0f));
			_bubbleSpeakers[i].AddThemeColorOverride("font_color", spkColor);
			_bubbleBodies[i].Text = b.Text;

			float alpha = b.RemainingSec < 0.9f ? Mathf.Clamp(b.RemainingSec / 0.9f, 0f, 1f) : 1f;
			p.Modulate = new Color(1f, 1f, 1f, alpha);

			// 尝试对齐说话者当前列/行 Y 坐标，并防止气泡之间上下重叠
			int visualIdx = _npcIdToIndex.TryGetValue(b.NpcId, out int idx) ? idx : Math.Clamp(b.NpcId, 0, Math.Max(0, agents.Count - 1));
			int row = visualIdx / Math.Max(1, _activeCols);
			float anchorY = Math.Clamp(row * (_activeCellSize + VSep), 4f, maxH);
			float y = i == 0 ? anchorY : MathF.Max(anchorY, usedBottomY + 8f);
			if (y > maxH) y = MathF.Max(4f, usedBottomY - 82f);
			float bubbleW = _compact720 ? 228f : 264f;
			p.Position = new Vector2(MathF.Max(0f, _bubbleLayer.Size.X - bubbleW), y);
			usedBottomY = y + MathF.Max(66f, p.Size.Y);
		}
	}

	/// <summary>
	/// 动态计算零滚动条最优列数与格子大小（优先保持最少列数与 46~52px 清晰度）：
	/// 24人=2列52px；50人1080p=3列52px；50人900p=3列49px；50人720p=4列51px；更大人口最高扩至6列。
	/// </summary>
	private void UpdateResponsiveGridLayout(int count, float availH)
	{
		int safeCount = Math.Max(1, count);
		int roundedH = Math.Max(200, (int)MathF.Round(availH));
		if (safeCount == _lastLayoutCount && roundedH == _lastLayoutAvailH && _compact720 == _lastLayoutCompact) return;
		_lastLayoutCount = safeCount;
		_lastLayoutAvailH = roundedH;
		_lastLayoutCompact = _compact720;

		int chosenCols = 6;
		float chosenCell = 36f;
		for (int cols = 2; cols <= 6; cols++)
		{
			int rows = (safeCount + cols - 1) / cols;
			float fitCell = (roundedH + VSep) / (float)rows - VSep;
			if (fitCell >= 46f)
			{
				chosenCols = cols;
				chosenCell = Math.Clamp(MathF.Floor(fitCell), 46f, AvatarCell.BaseCellSize);
				break;
			}
			if (cols == 6)
			{
				chosenCols = cols;
				chosenCell = Math.Clamp(MathF.Floor(fitCell), 30f, AvatarCell.BaseCellSize);
			}
		}

		_activeCols = chosenCols;
		_activeCellSize = chosenCell;
		_grid.Columns = chosenCols;

		for (int i = 0; i < _cells.Count; i++)
			_cells[i].ApplyCellSize(chosenCell);

		float stripW = chosenCols * chosenCell + Math.Max(0, chosenCols - 1) * HSep;
		float bubbleBudget = _compact720 ? 236f : 292f;
		_grid.OffsetLeft = -stripW;
		_grid.OffsetRight = 0f;
		_bubbleLayer.OffsetRight = -(stripW + (_compact720 ? 8f : 14f));
		_root.OffsetLeft = -(stripW + bubbleBudget);
		for (int i = 0; i < _bubbleBodies.Count; i++)
			_bubbleBodies[i].CustomMinimumSize = new Vector2(_compact720 ? 200f : 234f, 0f);
	}

	private static byte ResolveToolBadgeKind(CraftedTool tool)
	{
		float max = MathF.Max(tool.FireSuppression, MathF.Max(tool.MedicalProtection, MathF.Max(tool.CombatPower, MathF.Max(tool.BlastShielding, tool.MobilityUtility))));
		if (max <= 0.12f) return 0;
		if (tool.MedicalProtection >= max) return 1;
		if (tool.FireSuppression >= max) return 2;
		if (tool.CombatPower >= max) return 3;
		if (tool.BlastShielding >= max) return 4;
		return 0;
	}

	private static Color GetSkinColor(byte idx) => idx switch
	{
		0 => new(0.96f, 0.84f, 0.75f),
		1 => new(0.93f, 0.78f, 0.65f),
		2 => new(0.89f, 0.73f, 0.56f),
		3 => new(0.82f, 0.65f, 0.48f),
		4 => new(0.74f, 0.56f, 0.40f),
		5 => new(0.62f, 0.44f, 0.30f),
		6 => new(0.46f, 0.31f, 0.21f),
		_ => new(0.32f, 0.21f, 0.15f)
	};

	private static Color GetTopColor(byte idx) => idx switch
	{
		0 => new(0.22f, 0.46f, 0.72f),
		1 => new(0.76f, 0.28f, 0.28f),
		2 => new(0.24f, 0.56f, 0.42f),
		3 => new(0.84f, 0.66f, 0.26f),
		4 => new(0.54f, 0.38f, 0.66f),
		5 => new(0.82f, 0.84f, 0.86f),
		6 => new(0.26f, 0.30f, 0.36f),
		7 => new(0.86f, 0.48f, 0.32f),
		8 => new(0.20f, 0.62f, 0.66f),
		9 => new(0.68f, 0.54f, 0.42f),
		10 => new(0.74f, 0.40f, 0.56f),
		11 => new(0.36f, 0.48f, 0.30f),
		12 => new(0.95f, 0.97f, 0.99f),
		13 => new(0.11f, 0.20f, 0.42f),
		14 => new(0.95f, 0.48f, 0.08f),
		_ => new(0.18f, 0.22f, 0.28f)
	};

	private static Color GetHairColor(byte idx) => idx switch
	{
		0 => new(0.10f, 0.09f, 0.09f),
		1 => new(0.24f, 0.16f, 0.11f),
		2 => new(0.45f, 0.26f, 0.15f),
		3 => new(0.76f, 0.62f, 0.36f),
		4 => new(0.82f, 0.84f, 0.86f),
		_ => new(0.48f, 0.50f, 0.52f)
	};
}
