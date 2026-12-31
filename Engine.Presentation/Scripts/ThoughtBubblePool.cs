using System;
using System.Collections.Generic;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Broadcast;
using Godot;

namespace Engine.Presentation.UI;

/// <summary>
/// 观演模式专用：精巧迷你「头顶想法冒泡池」（💭 InnerMonologue）：
/// - 与右侧头像旁「说话气泡（SpeechBubble）」明确分工：心里想的浮在自己 3D 头顶，说出口的展示在右侧！
/// - 对象池上限 4 个、每条 <= 22 字、16s 去重、圆角云朵胶囊 + 两颗递减思想小圆点指向头顶，克制清爽不挡画面。
/// </summary>
public partial class ThoughtBubblePool : Control
{
	public const int MaxThoughtBubbles = 4;
	private const float HoldDurationSec = 5.4f;
	private const float PriorityHoldDurationSec = 11.0f;
	private const float FadeOutSec = 1.1f;
	private const float DedupeWindowSec = 16.0f;
	private const float MaxVisibleDistance = 240.0f;

	private sealed partial class ThoughtTailDots : Control
	{
		public ThoughtTailDots()
		{
			CustomMinimumSize = new Vector2(18f, 12f);
			Size = new Vector2(18f, 12f);
			MouseFilter = MouseFilterEnum.Ignore;
		}

		public override void _Draw()
		{
			Color fill = new(0.06f, 0.10f, 0.16f, 0.78f);
			Color rim = new(0.76f, 0.90f, 1.0f, 0.56f);
			DrawCircle(new Vector2(9f, 3.0f), 3.1f, fill);
			DrawArc(new Vector2(9f, 3.0f), 3.1f, 0f, Mathf.Tau, 12, rim, 1.0f, true);
			DrawCircle(new Vector2(9f, 9.2f), 1.9f, fill);
			DrawArc(new Vector2(9f, 9.2f), 1.9f, 0f, Mathf.Tau, 10, rim, 0.9f, true);
		}
	}

	private sealed class ThoughtSlot
	{
		public Control Wrapper = null!;
		public PanelContainer Pill = null!;
		public StyleBoxFlat PillStyle = null!;
		public Label TextLabel = null!;
		public ThoughtTailDots Dots = null!;
		public int NpcId = -1;
		public float RemainingSec;
		public float TotalSec;
		public bool IsPriority;
		public bool Active => NpcId >= 0 && RemainingSec > 0f;
	}

	private readonly ThoughtSlot[] _slots = new ThoughtSlot[MaxThoughtBubbles];
	private readonly Dictionary<string, float> _dedupeMap = new(32, StringComparer.Ordinal);
	private float _clockSec;

	public override void _Ready()
	{
		MouseFilter = MouseFilterEnum.Ignore;
		SetAnchorsPreset(LayoutPreset.FullRect);

		for (int i = 0; i < MaxThoughtBubbles; i++)
		{
			var wrapper = new Control
			{
				Name = $"ThoughtBubble_{i}",
				Visible = false,
				MouseFilter = MouseFilterEnum.Ignore
			};

			var vbox = new VBoxContainer
			{
				MouseFilter = MouseFilterEnum.Ignore
			};
			vbox.AddThemeConstantOverride("separation", 1);
			wrapper.AddChild(vbox);

			var pill = new PanelContainer
			{
				MouseFilter = MouseFilterEnum.Ignore
			};
			var pillStyle = new StyleBoxFlat
			{
				BgColor = new Color(0.06f, 0.10f, 0.16f, 0.74f),
				BorderColor = new Color(0.76f, 0.90f, 1.0f, 0.56f),
				BorderWidthLeft = 1,
				BorderWidthRight = 1,
				BorderWidthTop = 1,
				BorderWidthBottom = 1,
				CornerRadiusTopLeft = 12,
				CornerRadiusTopRight = 12,
				CornerRadiusBottomLeft = 12,
				CornerRadiusBottomRight = 12,
				ContentMarginLeft = 9,
				ContentMarginRight = 9,
				ContentMarginTop = 4,
				ContentMarginBottom = 4
			};
			pill.AddThemeStyleboxOverride("panel", pillStyle);
			vbox.AddChild(pill);

			var textLbl = new Label
			{
				AutowrapMode = TextServer.AutowrapMode.WordSmart,
				CustomMinimumSize = new Vector2(0f, 0f),
				HorizontalAlignment = HorizontalAlignment.Center,
				MouseFilter = MouseFilterEnum.Ignore
			};
			textLbl.AddThemeFontSizeOverride("font_size", 11);
			textLbl.AddThemeColorOverride("font_color", new Color(0.92f, 0.97f, 1.0f, 0.96f));
			textLbl.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.04f, 0.08f, 0.85f));
			textLbl.AddThemeConstantOverride("outline_size", 2);
			pill.AddChild(textLbl);

			var dotsCenter = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
			var dots = new ThoughtTailDots();
			dotsCenter.AddChild(dots);
			vbox.AddChild(dotsCenter);

			AddChild(wrapper);
			_slots[i] = new ThoughtSlot
			{
				Wrapper = wrapper,
				Pill = pill,
				PillStyle = pillStyle,
				TextLabel = textLbl,
				Dots = dots
			};
		}
	}

	public void ClearAll()
	{
		_dedupeMap.Clear();
		_clockSec = 0f;
		for (int i = 0; i < _slots.Length; i++)
		{
			_slots[i].NpcId = -1;
			_slots[i].RemainingSec = 0f;
			_slots[i].Wrapper.Visible = false;
		}
	}

	/// <summary>
	/// 推送一条精简的 NPC 内心想法至其 3D 头顶冒泡（自动裁剪 <= 22 字，16s 内同句去重）
	/// </summary>
	public void ShowThought(int npcId, string innerMonologue, bool isPriority = false)
	{
		if (npcId < 0 || string.IsNullOrWhiteSpace(innerMonologue)) return;
		string clean = innerMonologue.Replace('\r', ' ').Replace('\n', ' ').Trim();
		if (clean.Length < 2) return;
		if (clean.Length > 28) clean = clean[..27] + "…";

		string key = $"{npcId}:{SubtitleQueue.NormalizeSpeechKey(clean)}";
		if (_dedupeMap.TryGetValue(key, out float lastAt) && (_clockSec - lastAt) < DedupeWindowSec)
			return;
		_dedupeMap[key] = _clockSec;

		// 1. 优先复用该 NPC 自己已有的冒泡槽位
		ThoughtSlot? target = null;
		for (int i = 0; i < _slots.Length; i++)
		{
			if (_slots[i].Active && _slots[i].NpcId == npcId)
			{
				target = _slots[i];
				break;
			}
		}

		// 2. 空闲槽位
		if (target == null)
		{
			for (int i = 0; i < _slots.Length; i++)
			{
				if (!_slots[i].Active) { target = _slots[i]; break; }
			}
		}

		// 3. 满槽时淘汰非高优且剩余时间最短的冒泡
		if (target == null)
		{
			target = _slots[0];
			for (int i = 1; i < _slots.Length; i++)
			{
				var cand = _slots[i];
				bool betterEvict = (target.IsPriority && !cand.IsPriority)
					|| (target.IsPriority == cand.IsPriority && cand.RemainingSec < target.RemainingSec);
				if (betterEvict) target = cand;
			}
		}

		target.NpcId = npcId;
		// 现役 POV 主角/焦点角色头顶独白延长至 11.0s 并叠加淡金细边，强化人物内心戏存在感
		target.TotalSec = isPriority ? PriorityHoldDurationSec : HoldDurationSec;
		target.RemainingSec = target.TotalSec;
		target.IsPriority = isPriority;
		target.PillStyle.BorderColor = isPriority
			? new Color(1.0f, 0.78f, 0.28f, 0.90f)
			: new Color(0.76f, 0.90f, 1.0f, 0.56f);
		target.TextLabel.AddThemeColorOverride("font_color", isPriority
			? new Color(1.0f, 0.93f, 0.72f, 0.98f)
			: new Color(0.92f, 0.97f, 1.0f, 0.96f));
		target.TextLabel.Text = clean;
		target.TextLabel.CustomMinimumSize = new Vector2(MathF.Min(178f, MathF.Max(68f, clean.Length * 11.5f)), 0f);
		target.Wrapper.Visible = false;
	}

	public void UpdateThoughts(Camera3D camera, SimulationEngine engine, float deltaSec, int focusedNpcId)
	{
		_clockSec += deltaSec;
		if (!Visible) return;

		var agents = engine.Agents;
		Vector3 camPos = camera.GlobalPosition;
		Vector2 vpSize = GetViewportRect().Size;

		for (int i = 0; i < _slots.Length; i++)
		{
			var slot = _slots[i];
			if (!slot.Active)
			{
				slot.Wrapper.Visible = false;
				continue;
			}

			slot.RemainingSec -= deltaSec;
			if (slot.RemainingSec <= 0f || slot.NpcId < 0 || slot.NpcId >= agents.Count)
			{
				slot.NpcId = -1;
				slot.Wrapper.Visible = false;
				continue;
			}

			var npc = agents[slot.NpcId];
			if (!npc.IsAlive || npc.HasEscapedRegion || npc.ShelteredInId.HasValue || npc.IsBoardedEvacAircraft)
			{
				slot.NpcId = -1;
				slot.Wrapper.Visible = false;
				continue;
			}

			float drawX = npc.X + npc.VisualOffsetX;
			float drawZ = npc.Z + npc.VisualOffsetZ;
			float gy = engine.Layout.SampleTerrainHeight(drawX, drawZ);
			float floatBob = MathF.Sin(_clockSec * 2.8f + npc.Id) * 0.25f;
			float headY = gy + (npc.VehicleId != null ? 6.9f : 5.9f) + floatBob;
			Vector3 worldPos = new(drawX, headY, drawZ);

			if (worldPos.DistanceTo(camPos) > MaxVisibleDistance || camera.IsPositionBehind(worldPos))
			{
				slot.Wrapper.Visible = false;
				continue;
			}

			Vector2 screenPos = camera.UnprojectPosition(worldPos);
			Vector2 boxSize = slot.Wrapper.Size;
			if (boxSize.X < 10f) boxSize = new Vector2(140f, 36f);

			float x = screenPos.X - boxSize.X * 0.5f;
			float y = screenPos.Y - boxSize.Y;
			// 避开右侧头像列与顶部记分牌，避免出屏
			if (x < 10f || y < 84f || x + boxSize.X > vpSize.X - 180f || y + boxSize.Y > vpSize.Y - 14f)
			{
				slot.Wrapper.Visible = false;
				continue;
			}

			float elapsed = slot.TotalSec - slot.RemainingSec;
			float fadeIn = Mathf.Clamp(elapsed / 0.22f, 0f, 1f);
			float fadeOut = slot.RemainingSec < FadeOutSec ? Mathf.Clamp(slot.RemainingSec / FadeOutSec, 0f, 1f) : 1f;
			float boost = npc.Id == focusedNpcId ? 1.0f : 0.88f;

			slot.Wrapper.Position = new Vector2(x, y);
			slot.Wrapper.Modulate = new Color(1f, 1f, 1f, fadeIn * fadeOut * boost);
			slot.Wrapper.Visible = true;
		}
	}
}
