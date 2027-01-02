using System;
using System.Collections.Generic;
using Core.Simulation.Agents;
using Core.Simulation.BeliefSystem;
using Core.Simulation.World;
using Godot;

namespace Engine.Presentation.UI;

/// <summary>
/// 屏幕空间喊话气泡对象池（严格上限 15 个复用 UI 节点，零每帧创建销毁 GC）：
/// - 通过 Camera3D.UnprojectPosition 将气泡精准锚定在对应 NPC 头顶；
/// - 显示 5.0 秒并在最后 1.2 秒平滑淡出，超出视距或位于相机背面自动隐藏；
/// - 池满时自动淘汰最旧气泡复用，保证千人同屏渲染与 UI 零卡顿。
/// </summary>
public partial class SpeechBubblePool : Control
{
	public const int MaxBubbles = 15;
	private const float BubbleDurationSec = 5.0f;
	private const float FadeOutSec = 1.2f;
	private const float MaxVisibleDistance = 380f;

	private sealed class BubbleSlot
	{
		public PanelContainer Panel = null!;
		public StyleBoxFlat Style = null!;
		public TextureRect StickerIcon = null!;
		public Label RoleLabel = null!;
		public Label ReplyLabel = null!;
		public Label SpeechLabel = null!;
		public int NpcId = -1;
		public float RemainingSec;
		public bool Active => NpcId >= 0 && RemainingSec > 0f;
	}

	private readonly BubbleSlot[] _slots = new BubbleSlot[MaxBubbles];

	public override void _Ready()
	{
		MouseFilter = MouseFilterEnum.Ignore;
		SetAnchorsPreset(LayoutPreset.FullRect);

		for (int i = 0; i < MaxBubbles; i++)
		{
			var style = new StyleBoxFlat
			{
				BgColor = new Color(0.04f, 0.06f, 0.11f, 0.90f),
				BorderColor = new Color(0.62f, 0.72f, 0.85f, 0.88f),
				BorderWidthLeft = 2,
				BorderWidthRight = 2,
				BorderWidthTop = 2,
				BorderWidthBottom = 2,
				CornerRadiusTopLeft = 9,
				CornerRadiusTopRight = 9,
				CornerRadiusBottomLeft = 9,
				CornerRadiusBottomRight = 9,
				ContentMarginLeft = 10,
				ContentMarginRight = 10,
				ContentMarginTop = 7,
				ContentMarginBottom = 7
			};

			var panel = new PanelContainer
			{
				Name = $"Bubble_{i}",
				Visible = false,
				MouseFilter = MouseFilterEnum.Ignore
			};
			panel.AddThemeStyleboxOverride("panel", style);

			var hbox = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
			hbox.AddThemeConstantOverride("separation", 8);
			panel.AddChild(hbox);

			// 左侧 40×40 彩色图片表情贴纸（支持 NPC/KOL 互动发表情包！）
			var stickerIcon = new TextureRect
			{
				MouseFilter = MouseFilterEnum.Ignore,
				CustomMinimumSize = new Vector2(40, 40),
				ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
				StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
				SizeFlagsVertical = SizeFlags.ShrinkCenter
			};
			hbox.AddChild(stickerIcon);

			var vbox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
			vbox.AddThemeConstantOverride("separation", 2);
			hbox.AddChild(vbox);

			var roleLbl = new Label
			{
				MouseFilter = MouseFilterEnum.Ignore
			};
			roleLbl.AddThemeFontSizeOverride("font_size", 14);
			roleLbl.AddThemeColorOverride("font_color", new Color(0.76f, 0.92f, 1.0f));
			vbox.AddChild(roleLbl);

			var replyLbl = new Label
			{
				MouseFilter = MouseFilterEnum.Ignore,
				Visible = false
			};
			replyLbl.AddThemeFontSizeOverride("font_size", 13);
			replyLbl.AddThemeColorOverride("font_color", new Color(0.56f, 0.96f, 0.80f));
			vbox.AddChild(replyLbl);

			var speechLbl = new Label
			{
				MouseFilter = MouseFilterEnum.Ignore,
				AutowrapMode = TextServer.AutowrapMode.WordSmart,
				CustomMinimumSize = new Vector2(204, 0)
			};
			speechLbl.AddThemeFontSizeOverride("font_size", 16);
			speechLbl.AddThemeColorOverride("font_color", new Color(0.99f, 0.99f, 1.0f));
			vbox.AddChild(speechLbl);

			AddChild(panel);
			_slots[i] = new BubbleSlot
			{
				Panel = panel,
				Style = style,
				StickerIcon = stickerIcon,
				RoleLabel = roleLbl,
				ReplyLabel = replyLbl,
				SpeechLabel = speechLbl
			};
		}
	}

	public void ClearAll()
	{
		for (int i = 0; i < _slots.Length; i++)
		{
			_slots[i].NpcId = -1;
			_slots[i].RemainingSec = 0f;
			_slots[i].Panel.Visible = false;
		}
	}

	/// <summary>
	/// 实时流式逐字更新单个正在思考的 NPC 头顶气泡（SSE 增量打字机效果，无批量涌现感）
	/// </summary>
	public void ShowStreamingBubble(
		int npcId,
		string npcName,
		string occupation,
		bool isKol,
		string partialMonologue,
		string partialSpeech)
	{
		BubbleSlot? target = null;
		for (int i = 0; i < _slots.Length; i++)
		{
			if (_slots[i].Active && _slots[i].NpcId == npcId)
			{
				target = _slots[i];
				break;
			}
		}
		if (target == null)
		{
			for (int i = 0; i < _slots.Length; i++)
			{
				if (!_slots[i].Active) { target = _slots[i]; break; }
			}
		}
		if (target == null)
		{
			target = _slots[0];
			for (int i = 1; i < _slots.Length; i++)
				if (_slots[i].RemainingSec < target.RemainingSec) target = _slots[i];
		}

		string displayText;
		if (!string.IsNullOrWhiteSpace(partialSpeech))
			displayText = $"「{partialSpeech}▍」";
		else if (!string.IsNullOrWhiteSpace(partialMonologue))
			displayText = $"💭 {partialMonologue}▍";
		else
			displayText = "⚡ 正在独立分析路线与线索▍";

		target.NpcId = npcId;
		target.RemainingSec = 3.5f;
		target.Style.BorderColor = new Color(0.56f, 0.72f, 1.0f, 0.96f);
		target.StickerIcon.Texture = StickerTextureLibrary.GetSticker("craft_idea");
		target.RoleLabel.Text = isKol
			? $"⚡思考中 · 👑{npcName}({occupation})"
			: $"⚡思考中 · {npcName}({occupation})";
		target.ReplyLabel.Visible = false;
		target.SpeechLabel.Text = displayText;
		target.Panel.Modulate = Colors.White;
		target.Panel.Visible = true;
	}

	public void ShowBubble(
		int npcId,
		string npcName,
		AgentRole role,
		string speech,
		bool isPlayerFocused,
		bool isKol = false,
		bool isPlayerKol = false,
		KolIdeology ideology = KolIdeology.None,
		int followerCount = 0,
		string occupation = "",
		string doctrineTitle = "",
		string replyToName = "",
		string stickerId = "")
	{
		if (string.IsNullOrWhiteSpace(speech)) return;

		// 1. 优先复用该 NPC 已存在的气泡（避免同一人头顶重叠）
		BubbleSlot? target = null;
		for (int i = 0; i < _slots.Length; i++)
		{
			if (_slots[i].Active && _slots[i].NpcId == npcId)
			{
				target = _slots[i];
				break;
			}
		}

		// 2. 查找空闲槽位
		if (target == null)
		{
			for (int i = 0; i < _slots.Length; i++)
			{
				if (!_slots[i].Active)
				{
					target = _slots[i];
					break;
				}
			}
		}

		// 3. 15 槽位全满时复用剩余时长最短的旧气泡
		if (target == null)
		{
			target = _slots[0];
			for (int i = 1; i < _slots.Length; i++)
			{
				if (_slots[i].RemainingSec < target.RemainingSec)
					target = _slots[i];
			}
		}

		string headerTag;
		Color border;

		string occLabel = string.IsNullOrWhiteSpace(occupation)
			? (role switch
			{
				AgentRole.CommunityLeader => "社区领袖",
				AgentRole.Doctor          => "医生",
				AgentRole.Police          => "警员",
				AgentRole.Engineer        => "工程师",
				_                         => "市民"
			})
			: occupation;

		if (isKol)
		{
			string prefix = isPlayerKol ? "👑玩家KOL" : "👑KOL";
			string docLabel = !string.IsNullOrWhiteSpace(doctrineTitle) ? doctrineTitle : KolSystem.GetIdeologyName(ideology);
			headerTag = $"{npcName}({occLabel}) · {prefix}[{docLabel} · {followerCount}人]";
			border = isPlayerKol
				? new Color(0.82f, 0.35f, 1.0f, 0.98f)
				: ideology switch
				{
					KolIdeology.OrderlyEvacuation => new Color(0.18f, 0.86f, 1.0f, 0.95f),
					KolIdeology.FortifyAndHoard   => new Color(0.98f, 0.74f, 0.18f, 0.95f),
					KolIdeology.Denialist         => new Color(0.90f, 0.94f, 1.0f, 0.95f),
					KolIdeology.AnarchistLooter   => new Color(0.98f, 0.22f, 0.28f, 0.95f),
					_                             => new Color(0.98f, 0.78f, 0.22f, 0.95f)
				};
		}
		else
		{
			string roleIcon = role switch
			{
				AgentRole.CommunityLeader => "★",
				AgentRole.Doctor          => "✚",
				AgentRole.Police          => "★",
				AgentRole.Engineer        => "⚙",
				_                         => ""
			};
			headerTag = $"{npcName} · {roleIcon}{occLabel}";
			border = isPlayerFocused
				? new Color(0.20f, 0.92f, 1.0f, 0.95f)
				: role switch
				{
					AgentRole.CommunityLeader => new Color(0.98f, 0.78f, 0.22f, 0.92f),
					AgentRole.Doctor          => new Color(0.22f, 0.88f, 0.72f, 0.92f),
					AgentRole.Police          => new Color(0.32f, 0.64f, 1.0f, 0.92f),
					_                         => new Color(0.58f, 0.68f, 0.80f, 0.82f)
				};
		}

		target.NpcId = npcId;
		target.RemainingSec = BubbleDurationSec;
		target.Style.BorderColor = border;
		target.StickerIcon.Texture = StickerTextureLibrary.GetSticker(stickerId);
		target.RoleLabel.Text = headerTag;
		if (!string.IsNullOrWhiteSpace(replyToName))
		{
			target.ReplyLabel.Text = $"↩ 回复 @{replyToName}";
			target.ReplyLabel.Visible = true;
		}
		else
		{
			target.ReplyLabel.Visible = false;
		}
		target.SpeechLabel.Text = speech;
		target.Panel.Modulate = Colors.White;
		target.Panel.ResetSize();
	}

	public void UpdateBubbles(Camera3D camera, IReadOnlyList<NPCAgent> agents, CityLayout layout, float deltaSec)
	{
		Vector2 viewportSize = GetViewportRect().Size;
		Vector3 camPos = camera.GlobalPosition;

		for (int i = 0; i < _slots.Length; i++)
		{
			var slot = _slots[i];
			if (!slot.Active) continue;

			slot.RemainingSec -= deltaSec;
			if (slot.RemainingSec <= 0f || slot.NpcId < 0 || slot.NpcId >= agents.Count)
			{
				slot.NpcId = -1;
				slot.Panel.Visible = false;
				continue;
			}

			var npc = agents[slot.NpcId];
			if (!npc.IsAlive)
			{
				slot.NpcId = -1;
				slot.Panel.Visible = false;
				continue;
			}

			float groundY = layout.SampleTerrainHeight(npc.X, npc.Z);
			// 乘车时抬高到车顶上方，步行时锚定在角色头顶正上方
			float headOffset = npc.VehicleId != null ? 3.2f : 2.65f;
			Vector3 worldHead = new(npc.X, groundY + headOffset, npc.Z);

			if (camera.IsPositionBehind(worldHead) || camPos.DistanceTo(worldHead) > MaxVisibleDistance)
			{
				slot.Panel.Visible = false;
				continue;
			}

			Vector2 screenPos = camera.UnprojectPosition(worldHead);
			Vector2 panelSize = slot.Panel.Size;
			float px = screenPos.X - panelSize.X * 0.5f;
			float py = screenPos.Y - panelSize.Y - 8f;

			if (px + panelSize.X < 0 || px > viewportSize.X || py + panelSize.Y < 0 || py > viewportSize.Y)
			{
				slot.Panel.Visible = false;
				continue;
			}

			float alpha = slot.RemainingSec < FadeOutSec
				? Mathf.Clamp(slot.RemainingSec / FadeOutSec, 0f, 1f)
				: 1.0f;

			slot.Panel.Position = new Vector2(px, py);
			slot.Panel.Modulate = new Color(1f, 1f, 1f, alpha);
			slot.Panel.Visible = true;
		}
	}
}
