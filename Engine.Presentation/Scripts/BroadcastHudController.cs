using System;
using System.Collections.Generic;
using Core.Simulation.Broadcast;
using Godot;

namespace Engine.Presentation.UI;

/// <summary>
/// P2 16:9 横屏纯净观演 HUD（黄金五区安全布局）：
/// 1. 顶部居中：极简赛事记分牌（灾种/倒计时/存活/分段进度条 ■□/机坪）+ 6px 红蓝 PK 拔河预留条；
/// 2. 左中：电竞级 Killfeed（最多 2 条，4.5s 自动淡出，零杂音）；
/// 3. 右上（Y=108px，避开平台右上角叉号）：固定高度导播特写卡 + 镜头驻留进度条 + F2 切换科研 UI 小按钮；
/// 4. 底部居中（上抬 56px）：双层无框强描边大字幕（上行琥珀解说 + 下行 38px 粗白台词 + 可选英文）；
/// 5. 左下：8s 自动翻面互动小卡（🕵️ 全民破案 · 发 #查1~#6，无内奸局自动隐藏嫌疑页签）+ 常驻角落合规声明与实时秒级时钟。
/// </summary>
public sealed class BroadcastHudController
{
	private sealed class KillfeedSlot
	{
		public PanelContainer Panel = null!;
		public Label Label = null!;
		public float RemainingSec;
		public string Text = string.Empty;
		public Color Accent;
	}

	private readonly Control _root;
	private readonly Action _onToggleResearchUi;
	private readonly Action? _onResumeDirector;
	private readonly Action<int>? _onSelectNpc;
	private readonly Action? _onCancelAutoNext;
	private readonly NpcAvatarStripController _avatarStrip;
	private Label _lblOutageBanner = null!;
	private Label _lblFocusIntentChip = null!;
	private Button _btnStayForReview = null!;

	// 左上极简「火种主角档案卡」（含 4 格弧光进度 + 3 动态羁绊签）+ 2.5s 心境转折 Toast + 3.5s 传火横幅 + 4.5s 定妆卡 + 双轨特写字幕
	private readonly VBoxContainer _feedVBox;
	private readonly PanelContainer _torchCardPanel;
	private readonly Label _lblTorchHeader;
	private readonly Label _lblTorchMeta;
	private readonly Label _lblTorchGoal;
	private readonly Label _lblTorchArcTrack;
	private readonly Label _lblTorchBonds;
	private readonly PanelContainer _arcToastPanel;
	private readonly Label _lblArcToast;
	private float _arcToastRemainSec;
	private const float ArcToastDurationSec = 2.5f;
	private readonly PanelContainer _torchRelayPanel;
	private readonly Label _lblTorchRelayTitle;
	private readonly Label _lblTorchRelaySub;
	private readonly Label _lblTorchRelayBio;
	private float _torchRelayRemainSec;
	private const float TorchRelayBannerDurationSec = 3.5f;
	private readonly CenterContainer _relicAwakenCenter;
	private readonly PanelContainer _relicAwakenPanel;
	private readonly Label _lblRelicAwakenTitle;
	private readonly Label _lblRelicAwakenSub;
	private float _relicAwakenRemainSec;
	private float _relicAwakenTotalSec = 5.0f;
	private readonly PanelContainer _povOpeningPanel;
	private readonly Label _lblPovOpeningTitle;
	private readonly Label _lblPovOpeningSub;
	private readonly Label _lblPovOpeningInherit;
	private float _povOpeningRemainSec;
	private const float PovOpeningDurationSec = 4.5f;
	private readonly VBoxContainer _povDualSubAnchor;
	private readonly PanelContainer _povDualSubPanel;
	private readonly VBoxContainer _povSubVBox;
	private readonly Label _lblPovDualMono;
	private readonly Label _lblPovDualSpeech;
	private readonly Label _lblPovDualExchange;
	private readonly VBoxContainer _narrationAnchor;
	private readonly PanelContainer _narrationPanel;
	private readonly VBoxContainer _narrationVBox;
	private float _povDualSubRemainSec;
	private float _povSpeechSubRemainSec;
	private float _povExchangeRemainSec;
	private bool _povShowingLlmSubtitle;
	private string _povLastStatusLine = string.Empty;
	public bool HasActivePovLlmSubtitle => _povShowingLlmSubtitle && _povDualSubRemainSec > 0.05f;
	private bool _lastCompact720;
	private bool _layoutInitialized;
	private readonly HBoxContainer _scoreRow;
	private readonly PanelContainer _flipPanel;
	private readonly CenterContainer _onsetCenter;
	private readonly CenterContainer _relayCenter;
	private readonly CenterContainer _openingCenter;
	private readonly Label _lblComplianceClockRef;
	private readonly PanelContainer _dirPanel;
	private readonly Control _leftTopAnchorRef;
	private readonly Control _leftBottomRef;

	// 顶部居中极简胶囊战况顶条（BroadcastStatusStrip，高度 <= 40px，与三段 BGM 氛围同步）
	private readonly CenterContainer _topStatusStrip;
	private readonly PanelContainer _scorePanel;
	private readonly StyleBoxFlat _scorePanelStyle;
	private readonly bool _statusStripEnabled;
	private int _lastSolvedSteps = -1;
	private float _cluePulseRemainSec;
	private readonly Label _lblDisaster;
	private readonly Label _lblCountdown;
	private readonly Label _lblAlive;
	private readonly Label _lblClueLabel;
	private readonly Panel[] _cluePips = new Panel[6];
	private readonly StyleBoxFlat _cluePipOnStyle;
	private readonly StyleBoxFlat _cluePipActiveStyle;
	private readonly StyleBoxFlat _cluePipOffStyle;
	private readonly Label _lblHelipad;
	private readonly ProgressBar _pkTugBar;
	private readonly StyleBoxFlat _moodFillCalm;
	private readonly StyleBoxFlat _moodFillTension;
	private readonly StyleBoxFlat _moodFillClimax;

	// 左中 Killfeed（上限 2 条，4.5s 淡出）
	private readonly KillfeedSlot[] _killfeed = new KillfeedSlot[2];

	// 右上紧凑单行迷你导播胶囊（腾空整个右侧边栏给 NPC 头像三环与对话气泡）
	private readonly Label _lblDirectorReason;
	private readonly Label _lblDirectorName;
	private readonly Label _lblDirectorMeta;
	private readonly ProgressBar _directorHoldBar;
	private readonly Button _btnResumeDirector;
	private readonly Button _btnResearchToggle;

	// 左下互动区上方的紧凑投票统计小符号徽章（拔河 / 切镜票 / 冠名 / 嫌疑票）
	private readonly PanelContainer _voteStatsPanel;
	private readonly Label _lblVoteTug;
	private readonly Label _lblVoteCam;
	private readonly Label _lblVoteTitle;
	private readonly Label _lblVoteSuspect;

	// 底部极简警报提示（去掉笨重大字幕框，仅在 12s 神迹对冲时轻透亮出）
	private readonly Label _lblNarration;
	private readonly Label _lblSubtitleMain;
	private readonly Label _lblSubtitleSubEn;

	// 左下 8s 自动翻面卡 + 角落合规声明
	private readonly Label _lblFlipTitle;
	private readonly Label _lblFlipLine1;
	private readonly Label _lblFlipLine2;
	private readonly Label _lblComplianceClock;

	// 屏幕正中突破与全城大捷特写（直接挂载于顶级 CanvasLayer，观演模式与 F2 科研模式均清晰可见，全程鼠标穿透）
	private readonly CenterContainer _milestoneCenter;
	private readonly PanelContainer _milestoneCard;
	private readonly ColorRect _milestoneTopLine;
	private readonly ColorRect _milestoneBottomLine;
	private readonly Label _lblMilestoneKicker;
	private readonly Label _lblMilestoneTitle;
	private readonly Label _lblMilestoneSub;
	private float _milestoneRemainSec;
	private float _milestoneTotalSec;
	private bool _milestoneIsGrand;
	private string _finaleBaseSubText = string.Empty;
	private bool _isFinaleAutoNextActive;

	// 全灾种统一登场与满破拦截 3s 红金/蓝金电影告警标题带 + 次要小卡临时淡出 + 34px 目击冲击字幕
	private readonly PanelContainer _onsetBannerPanel;
	private readonly StyleBoxFlat _onsetBannerStyle;
	private readonly Label _lblOnsetBannerTitle;
	private readonly Label _lblOnsetBannerSub;
	private float _onsetBannerRemainSec;
	private float _witnessSubtitleRemainSec;
	private Control _leftTopSideGroup = null!;
	private Control _leftBottomSideGroup = null!;
	private float _sideCardAlpha = 1.0f;

	private float _flipTimerSec;
	private int _flipPageIndex;
	private string _activeNarration = string.Empty;
	private string _activeNarrationEn = string.Empty;

	public bool Visible
	{
		get => _root.Visible;
		set => _root.Visible = value;
	}

	public int FlipPageIndex => _flipPageIndex;

	public BroadcastHudController(CanvasLayer parentCanvas, Theme hudTheme, Action onToggleResearchUi, Action? onResumeDirector = null, Action<int>? onSelectNpc = null, Action? onCancelAutoNext = null)
	{
		_onToggleResearchUi = onToggleResearchUi;
		_onResumeDirector = onResumeDirector;
		_onSelectNpc = onSelectNpc;
		_onCancelAutoNext = onCancelAutoNext;

		_root = new Control
		{
			Name = "BroadcastHudRoot",
			Theme = hudTheme,
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		parentCanvas.AddChild(_root);

		// ==================== 1. 顶部居中极简胶囊战况顶条（高度 <= 40px，支持 BROADCAST_HUD_ENABLED=0 隐藏） ====================
		string? envHud = System.Environment.GetEnvironmentVariable("BROADCAST_HUD_ENABLED");
		_statusStripEnabled = string.IsNullOrWhiteSpace(envHud)
			|| envHud.Trim().ToLowerInvariant() is not ("0" or "false" or "no" or "off");

		_topStatusStrip = new CenterContainer
		{
			AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 0f,
			OffsetTop = 6f, OffsetBottom = 52f,
			Visible = _statusStripEnabled,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_root.AddChild(_topStatusStrip);

		_scorePanelStyle = MakeGlassStyle(new Color(0.04f, 0.07f, 0.12f, 0.88f), new Color(0.32f, 0.82f, 0.96f, 0.72f), 14, 16, 5);
		_scorePanel = new PanelContainer
		{
			CustomMinimumSize = new Vector2(0f, 36f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_scorePanel.AddThemeStyleboxOverride("panel", _scorePanelStyle);
		_topStatusStrip.AddChild(_scorePanel);

		var scoreVBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		scoreVBox.AddThemeConstantOverride("separation", 3);
		_scorePanel.AddChild(scoreVBox);

		var scoreRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		scoreRow.AddThemeConstantOverride("separation", 10);
		scoreVBox.AddChild(scoreRow);
		_scoreRow = scoreRow;

		_lblDisaster = MakeHudLabel("第1代 · 灾难推演", 15, new Color(0.97f, 0.98f, 1.0f), outlineSize: 3);
		_lblDisaster.ClipText = false;
		scoreRow.AddChild(_lblDisaster);

		_lblCountdown = MakeHudLabel("T-28:00", 17, new Color(1.0f, 0.86f, 0.36f), outlineSize: 3);
		scoreRow.AddChild(_lblCountdown);

		_lblAlive = MakeHudLabel("存活 24/24", 14, new Color(0.58f, 0.98f, 0.78f), outlineSize: 3);
		scoreRow.AddChild(_lblAlive);

		var clueRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		clueRow.AddThemeConstantOverride("separation", 4);
		scoreRow.AddChild(clueRow);

		_lblClueLabel = MakeHudLabel("解谜 0/3", 14, new Color(0.62f, 0.92f, 1.0f), outlineSize: 3);
		clueRow.AddChild(_lblClueLabel);

		_cluePipOnStyle = MakeSolidBar(new Color(0.22f, 0.90f, 0.68f, 0.96f), 3);
		_cluePipActiveStyle = MakeSolidBar(new Color(1.0f, 0.78f, 0.24f, 0.96f), 3);
		_cluePipOffStyle = new StyleBoxFlat
		{
			BgColor = new Color(0.14f, 0.22f, 0.34f, 0.85f),
			BorderColor = new Color(0.42f, 0.68f, 0.92f, 0.55f),
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3
		};
		for (int i = 0; i < _cluePips.Length; i++)
		{
			var pip = new Panel
			{
				CustomMinimumSize = new Vector2(11f, 8f),
				SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
				MouseFilter = Control.MouseFilterEnum.Ignore
			};
			pip.AddThemeStyleboxOverride("panel", _cluePipOffStyle);
			clueRow.AddChild(pip);
			_cluePips[i] = pip;
		}

		_lblHelipad = MakeHudLabel("撤离 0/8", 14, new Color(1.0f, 0.78f, 0.44f), outlineSize: 3);
		_lblHelipad.Visible = false;
		scoreRow.AddChild(_lblHelipad);

		_moodFillCalm = MakeSolidBar(new Color(0.27f, 0.78f, 0.91f, 0.92f), 2);
		_moodFillTension = MakeSolidBar(new Color(0.96f, 0.65f, 0.14f, 0.94f), 2);
		_moodFillClimax = MakeSolidBar(new Color(0.94f, 0.32f, 0.32f, 0.96f), 2);

		// 3px 氛围/PK 细进度条（Calm 蓝青 / Tension 琥珀 / Climax 赤红）
		_pkTugBar = new ProgressBar
		{
			MinValue = 0, MaxValue = 100, Value = 50,
			ShowPercentage = false,
			CustomMinimumSize = new Vector2(360f, 3f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_pkTugBar.AddThemeStyleboxOverride("background", MakeSolidBar(new Color(0.18f, 0.24f, 0.34f, 0.70f), 2));
		_pkTugBar.AddThemeStyleboxOverride("fill", _moodFillCalm);
		scoreVBox.AddChild(_pkTugBar);

		// ==================== 2. 左中电竞级 Killfeed（上限 2 条，4.5s 自动淡出，长句自动换行完整显示不截断） ====================
		var feedVBox = new VBoxContainer
		{
			AnchorLeft = 0f, AnchorTop = 0f,
			OffsetLeft = 14f, OffsetTop = 94f, OffsetRight = 660f, OffsetBottom = 300f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_feedVBox = feedVBox;
		feedVBox.AddThemeConstantOverride("separation", 6);
		_root.AddChild(feedVBox);

		for (int i = 0; i < _killfeed.Length; i++)
		{
			var panel = new PanelContainer
			{
				Visible = false,
				SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
				MouseFilter = Control.MouseFilterEnum.Ignore
			};
			panel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.06f, 0.08f, 0.13f, 0.78f), new Color(1.0f, 0.72f, 0.28f, 0.72f), 8, 12, 5));
			var lbl = MakeHudLabel(string.Empty, 14, new Color(0.98f, 0.97f, 0.94f));
			lbl.ClipText = false;
			lbl.AutowrapMode = TextServer.AutowrapMode.Off;
			panel.AddChild(lbl);
			feedVBox.AddChild(panel);
			_killfeed[i] = new KillfeedSlot { Panel = panel, Label = lbl };
		}

		// ==================== 3. 左上极简迷你导播胶囊 + F2 科研UI 按钮（放宽外框避免长人名/任务/接管倒计时被裁切） ====================
		var leftTopAnchor = new VBoxContainer
		{
			AnchorLeft = 0f, AnchorRight = 0f, AnchorTop = 0f,
			OffsetLeft = 14f, OffsetRight = 560f, OffsetTop = 10f, OffsetBottom = 220f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_leftTopSideGroup = leftTopAnchor;
		_leftTopAnchorRef = leftTopAnchor;
		leftTopAnchor.AddThemeConstantOverride("separation", 4);
		_root.AddChild(leftTopAnchor);

		var dirPanel = new PanelContainer
		{
			CustomMinimumSize = new Vector2(216f, 0f),
			SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_dirPanel = dirPanel;
		dirPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.04f, 0.07f, 0.13f, 0.84f), new Color(0.32f, 0.84f, 1.0f, 0.64f), 8, 10, 5));
		leftTopAnchor.AddChild(dirPanel);

		var dirVBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		dirVBox.AddThemeConstantOverride("separation", 2);
		dirPanel.AddChild(dirVBox);

		var dirTopRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		dirTopRow.AddThemeConstantOverride("separation", 6);
		dirVBox.AddChild(dirTopRow);

		_lblDirectorReason = MakeHudLabel("自动", 12, new Color(0.54f, 0.92f, 1.0f), outlineSize: 2);
		dirTopRow.AddChild(_lblDirectorReason);

		_lblDirectorName = MakeHudLabel("巡游", 13, Colors.White, outlineSize: 2);
		dirTopRow.AddChild(_lblDirectorName);

		_lblFocusIntentChip = MakeHudLabel("", 11, new Color(1.0f, 0.88f, 0.44f));
		_lblFocusIntentChip.Visible = false;
		dirTopRow.AddChild(_lblFocusIntentChip);

		_lblDirectorMeta = MakeHudLabel("", 10, new Color(0.80f, 0.86f, 0.94f));
		_lblDirectorMeta.Visible = false;
		dirVBox.AddChild(_lblDirectorMeta);

		_directorHoldBar = new ProgressBar
		{
			MinValue = 0, MaxValue = 100, Value = 0,
			ShowPercentage = false,
			CustomMinimumSize = new Vector2(0f, 3f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_directorHoldBar.AddThemeStyleboxOverride("background", MakeSolidBar(new Color(0.16f, 0.22f, 0.34f, 0.65f), 2));
		_directorHoldBar.AddThemeStyleboxOverride("fill", MakeSolidBar(new Color(0.28f, 0.86f, 1.0f, 0.92f), 2));
		dirVBox.AddChild(_directorHoldBar);

		var toggleRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Begin, MouseFilter = Control.MouseFilterEnum.Ignore };
		toggleRow.AddThemeConstantOverride("separation", 5);
		leftTopAnchor.AddChild(toggleRow);

		_btnResearchToggle = new Button
		{
			Text = "F2 科研UI",
			CustomMinimumSize = new Vector2(78f, 22f),
			FocusMode = Control.FocusModeEnum.None
		};
		_btnResearchToggle.AddThemeFontSizeOverride("font_size", 11);
		_btnResearchToggle.AddThemeStyleboxOverride("normal", MakeGlassStyle(new Color(0.06f, 0.09f, 0.16f, 0.72f), new Color(0.36f, 0.56f, 0.80f, 0.50f), 6, 7, 2));
		_btnResearchToggle.Pressed += () => _onToggleResearchUi();
		toggleRow.AddChild(_btnResearchToggle);

		_btnResumeDirector = new Button
		{
			Text = "恢复导播",
			Visible = false,
			CustomMinimumSize = new Vector2(72f, 22f),
			FocusMode = Control.FocusModeEnum.None
		};
		_btnResumeDirector.AddThemeFontSizeOverride("font_size", 11);
		_btnResumeDirector.AddThemeStyleboxOverride("normal", MakeGlassStyle(new Color(0.16f, 0.12f, 0.05f, 0.86f), new Color(1.0f, 0.76f, 0.28f, 0.80f), 6, 7, 2));
		_btnResumeDirector.AddThemeColorOverride("font_color", new Color(1.0f, 0.86f, 0.42f));
		_btnResumeDirector.Pressed += () => _onResumeDirector?.Invoke();
		toggleRow.AddChild(_btnResumeDirector);

		_btnStayForReview = new Button
		{
			Text = "留在本局复盘",
			Visible = false,
			CustomMinimumSize = new Vector2(92f, 22f),
			FocusMode = Control.FocusModeEnum.None
		};
		_btnStayForReview.AddThemeFontSizeOverride("font_size", 11);
		_btnStayForReview.AddThemeStyleboxOverride("normal", MakeGlassStyle(new Color(0.18f, 0.08f, 0.08f, 0.88f), new Color(1.0f, 0.48f, 0.44f, 0.88f), 6, 7, 2));
		_btnStayForReview.AddThemeColorOverride("font_color", new Color(1.0f, 0.86f, 0.82f));
		_btnStayForReview.Pressed += () =>
		{
			_isFinaleAutoNextActive = false;
			_btnStayForReview.Visible = false;
			_onCancelAutoNext?.Invoke();
		};
		toggleRow.AddChild(_btnStayForReview);

		// 左上极简「火种主角卡」（高对比深底 >=0.88，字号 13~15px，保证明亮地面清晰可读）
		_torchCardPanel = new PanelContainer
		{
			Visible = false,
			CustomMinimumSize = new Vector2(248f, 0f),
			SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_torchCardPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.08f, 0.05f, 0.02f, 0.88f), new Color(1.0f, 0.68f, 0.22f, 0.90f), 9, 12, 6));
		leftTopAnchor.AddChild(_torchCardPanel);

		var torchBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		torchBox.AddThemeConstantOverride("separation", 3);
		_torchCardPanel.AddChild(torchBox);

		_lblTorchHeader = MakeHudLabel("第1代火种", 15, new Color(1.0f, 0.84f, 0.38f), outlineSize: 3);
		torchBox.AddChild(_lblTorchHeader);

		_lblTorchMeta = MakeHudLabel("血100% · 粮2.0天", 13, new Color(0.98f, 0.96f, 0.90f), outlineSize: 2);
		torchBox.AddChild(_lblTorchMeta);

		_lblTorchGoal = MakeHudLabel("目标：观察局势", 13, new Color(0.56f, 0.94f, 1.0f), outlineSize: 2);
		_lblTorchGoal.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		torchBox.AddChild(_lblTorchGoal);

		_lblTorchArcTrack = MakeHudLabel("初临 ○—○ 触动 —○ 蜕变 —○ 终局", 12, new Color(1.0f, 0.86f, 0.46f), outlineSize: 2);
		torchBox.AddChild(_lblTorchArcTrack);

		_lblTorchBonds = MakeHudLabel("", 12, new Color(0.82f, 0.93f, 1.0f), outlineSize: 2);
		_lblTorchBonds.Visible = false;
		torchBox.AddChild(_lblTorchBonds);

		// 心境转折 2.5s 轻量金边 Toast（紧贴档案卡下方，动态让位 Killfeed 绝不重叠）
		_arcToastPanel = new PanelContainer
		{
			Visible = false,
			SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_arcToastPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.20f, 0.12f, 0.03f, 0.86f), new Color(1.0f, 0.80f, 0.28f, 0.92f), 7, 10, 4));
		leftTopAnchor.AddChild(_arcToastPanel);

		_lblArcToast = MakeHudLabel("", 11, new Color(1.0f, 0.90f, 0.56f));
		_arcToastPanel.AddChild(_lblArcToast);

		// 断流 15s 诚实系统重连提示条（仅当 API 静默 >= 15s 时显现，平时 100% 隐藏）
		_lblOutageBanner = MakeHudLabel("", 11, new Color(1.0f, 0.84f, 0.46f));
		_lblOutageBanner.Visible = false;
		_lblOutageBanner.HorizontalAlignment = HorizontalAlignment.Center;
		_lblOutageBanner.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		_lblOutageBanner.AnchorLeft = 0.25f;
		_lblOutageBanner.AnchorRight = 0.75f;
		_lblOutageBanner.AnchorTop = 0f;
		_lblOutageBanner.OffsetTop = 80f;
		_lblOutageBanner.OffsetBottom = 108f;
		_root.AddChild(_lblOutageBanner);

		// 右侧 NPC 圆形头像状态栏 + 三环(血/粮/恐) + 皇冠(KOL)/笑面虎面具(内奸) + 左侧弹出不重复对话气泡
		_avatarStrip = new NpcAvatarStripController(_root, id => _onSelectNpc?.Invoke(id));

		// ==================== 4. 底部高对比圆角警报字幕条（显式宽度 + ExpandFill 防塌缩，位于双轨字幕上方且底边 >= 74px 避开 YouTube 进度条） ====================
		_narrationAnchor = new VBoxContainer
		{
			Name = "BottomNarrationAnchor",
			AnchorLeft = 0.5f, AnchorRight = 0.5f, AnchorTop = 1f, AnchorBottom = 1f,
			OffsetLeft = -460f, OffsetRight = 460f, OffsetTop = -260f, OffsetBottom = -184f,
			GrowHorizontal = Control.GrowDirection.Both,
			GrowVertical = Control.GrowDirection.Begin,
			Alignment = BoxContainer.AlignmentMode.End,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_root.AddChild(_narrationAnchor);

		_narrationPanel = new PanelContainer
		{
			Visible = false,
			CustomMinimumSize = new Vector2(920f, 0f),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			GrowHorizontal = Control.GrowDirection.Both,
			GrowVertical = Control.GrowDirection.Begin,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_narrationPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.03f, 0.05f, 0.08f, 0.86f), new Color(1.0f, 0.82f, 0.36f, 0.65f), 10, 16, 7));
		_narrationAnchor.AddChild(_narrationPanel);

		_narrationVBox = new VBoxContainer
		{
			CustomMinimumSize = new Vector2(888f, 0f),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_narrationVBox.AddThemeConstantOverride("separation", 2);
		_narrationPanel.AddChild(_narrationVBox);

		_lblNarration = MakeOutlinedSubtitleLabel(18, new Color(1.0f, 0.86f, 0.40f), outlineSize: 4);
		_lblNarration.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_lblNarration.CustomMinimumSize = new Vector2(888f, 0f);
		_narrationVBox.AddChild(_lblNarration);

		_lblSubtitleMain = MakeOutlinedSubtitleLabel(20, Colors.White, outlineSize: 4);
		_lblSubtitleMain.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_lblSubtitleMain.CustomMinimumSize = new Vector2(888f, 0f);
		_lblSubtitleMain.Visible = false;
		_narrationVBox.AddChild(_lblSubtitleMain);

		_lblSubtitleSubEn = MakeOutlinedSubtitleLabel(13, new Color(0.90f, 0.93f, 0.98f, 0.92f), outlineSize: 3);
		_lblSubtitleSubEn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_lblSubtitleSubEn.CustomMinimumSize = new Vector2(888f, 0f);
		_lblSubtitleSubEn.Visible = false;
		_narrationVBox.AddChild(_lblSubtitleSubEn);

		// ==================== 5. 左下紧凑投票小徽章 + 高对比互动口令卡（底边上抬 72px 避开 YouTube 左下播放/音量按钮） ====================
		var leftBottom = new VBoxContainer
		{
			AnchorLeft = 0f, AnchorTop = 1f, AnchorBottom = 1f,
			OffsetLeft = 14f, OffsetTop = -310f, OffsetRight = 320f, OffsetBottom = -72f,
			Alignment = BoxContainer.AlignmentMode.End,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_leftBottomSideGroup = leftBottom;
		_leftBottomRef = leftBottom;
		leftBottom.AddThemeConstantOverride("separation", 5);
		_root.AddChild(leftBottom);

		_voteStatsPanel = new PanelContainer
		{
			Visible = false,
			SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_voteStatsPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.03f, 0.05f, 0.09f, 0.86f), new Color(0.46f, 0.72f, 0.96f, 0.65f), 8, 11, 6));
		leftBottom.AddChild(_voteStatsPanel);

		var voteVBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		voteVBox.AddThemeConstantOverride("separation", 2);
		_voteStatsPanel.AddChild(voteVBox);

		_lblVoteTug = MakeHudLabel("[战] 蓝0 : 红0", 12, new Color(0.92f, 0.96f, 1.0f));
		voteVBox.AddChild(_lblVoteTug);
		_lblVoteCam = MakeHudLabel("[镜] 坪0/3 · 领0/3 · 疑0/3", 12, new Color(0.80f, 0.90f, 1.0f));
		voteVBox.AddChild(_lblVoteCam);
		_lblVoteTitle = MakeHudLabel("[冠] 蓝0/4 · 红0/4", 12, new Color(1.0f, 0.86f, 0.48f));
		voteVBox.AddChild(_lblVoteTitle);
		_lblVoteSuspect = MakeHudLabel("", 12, new Color(0.98f, 0.80f, 0.70f));
		_lblVoteSuspect.Visible = false;
		voteVBox.AddChild(_lblVoteSuspect);

		var flipPanel = new PanelContainer
		{
			CustomMinimumSize = new Vector2(268f, 0f),
			SizeFlagsHorizontal = Control.SizeFlags.ShrinkBegin,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_flipPanel = flipPanel;
		flipPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.03f, 0.05f, 0.09f, 0.88f), new Color(1.0f, 0.76f, 0.30f, 0.78f), 9, 12, 7));
		leftBottom.AddChild(flipPanel);

		var flipVBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		flipVBox.AddThemeConstantOverride("separation", 3);
		flipPanel.AddChild(flipVBox);

		_lblFlipTitle = MakeHudLabel(BroadcastStateBuilder.PullCardTitle, 14, new Color(1.0f, 0.86f, 0.40f), outlineSize: 2);
		flipVBox.AddChild(_lblFlipTitle);
		_lblFlipLine1 = MakeHudLabel("口令: #投票 / #预测 / #看 姓名", 13, new Color(0.98f, 0.98f, 1.0f), outlineSize: 2);
		_lblFlipLine1.ClipText = false;
		flipVBox.AddChild(_lblFlipLine1);
		_lblFlipLine2 = MakeHudLabel("切镜: 7机坪 · 8领袖 · 9焦点", 13, new Color(0.84f, 0.92f, 1.0f), outlineSize: 2);
		_lblFlipLine2.ClipText = false;
		flipVBox.AddChild(_lblFlipLine2);

		// 合规标识与实时时钟独立锚定左下底角，始终常驻可见且与上方互动口令卡片留出 ~26px 清晰间距
		_lblComplianceClock = MakeOutlinedSubtitleLabel(11, new Color(0.88f, 0.92f, 0.98f, 0.90f), outlineSize: 3);
		_lblComplianceClock.AnchorLeft = 0f;
		_lblComplianceClock.AnchorTop = 1f;
		_lblComplianceClock.AnchorBottom = 1f;
		_lblComplianceClock.OffsetLeft = 18f;
		_lblComplianceClock.OffsetTop = -28f;
		_lblComplianceClock.OffsetRight = 460f;
		_lblComplianceClock.OffsetBottom = -10f;
		_lblComplianceClock.HorizontalAlignment = HorizontalAlignment.Left;
		_lblComplianceClock.Text = $"{BroadcastStateBuilder.ComplianceDeclaration} · {DateTimeOffset.Now:HH:mm:ss}";
		_lblComplianceClockRef = _lblComplianceClock;
		_root.AddChild(_lblComplianceClock);

		// ==================== 6. 屏幕正中线索突破 / 全城大捷文字特写（独立挂载 parentCanvas，F2 模式同样清晰可见！） ====================
		_milestoneCenter = new CenterContainer
		{
			Name = "CenterMilestoneFeature",
			Visible = false,
			AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = 0.28f, AnchorBottom = 0.56f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		parentCanvas.AddChild(_milestoneCenter);

		_milestoneCard = new PanelContainer
		{
			CustomMinimumSize = new Vector2(560f, 0f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_milestoneCard.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.04f, 0.08f, 0.14f, 0.80f), new Color(0.32f, 0.88f, 1.0f, 0.82f), 14, 34, 18));
		_milestoneCenter.AddChild(_milestoneCard);

		var msBox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
		msBox.AddThemeConstantOverride("separation", 7);
		_milestoneCard.AddChild(msBox);

		_milestoneTopLine = new ColorRect { CustomMinimumSize = new Vector2(440f, 2f), Color = new Color(0.32f, 0.90f, 1.0f, 0.85f), MouseFilter = Control.MouseFilterEnum.Ignore };
		msBox.AddChild(_milestoneTopLine);

		_lblMilestoneKicker = MakeOutlinedSubtitleLabel(14, new Color(0.46f, 0.92f, 1.0f), outlineSize: 3);
		msBox.AddChild(_lblMilestoneKicker);

		_lblMilestoneTitle = MakeOutlinedSubtitleLabel(34, new Color(1.0f, 0.98f, 0.92f), outlineSize: 6);
		msBox.AddChild(_lblMilestoneTitle);

		_lblMilestoneSub = MakeOutlinedSubtitleLabel(16, new Color(0.86f, 0.93f, 1.0f), outlineSize: 3);
		msBox.AddChild(_lblMilestoneSub);

		_milestoneBottomLine = new ColorRect { CustomMinimumSize = new Vector2(440f, 2f), Color = new Color(1.0f, 0.82f, 0.30f, 0.80f), MouseFilter = Control.MouseFilterEnum.Ignore };
		msBox.AddChild(_milestoneBottomLine);

		// ==================== 7. 顶部记分牌下方 3s 半透明红金/蓝金电影告警标题带 ====================
		var onsetCenter = new CenterContainer
		{
			Name = "DisasterOnsetBanner",
			AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 0f,
			OffsetTop = 86f, OffsetBottom = 158f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_onsetCenter = onsetCenter;
		parentCanvas.AddChild(onsetCenter);

		_onsetBannerStyle = MakeGlassStyle(new Color(0.28f, 0.04f, 0.04f, 0.78f), new Color(1.0f, 0.76f, 0.28f, 0.90f), 12, 32, 10);
		_onsetBannerPanel = new PanelContainer
		{
			Visible = false,
			CustomMinimumSize = new Vector2(480f, 0f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_onsetBannerPanel.AddThemeStyleboxOverride("panel", _onsetBannerStyle);
		onsetCenter.AddChild(_onsetBannerPanel);

		var obBox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
		obBox.AddThemeConstantOverride("separation", 2);
		_onsetBannerPanel.AddChild(obBox);

		_lblOnsetBannerTitle = MakeOutlinedSubtitleLabel(20, new Color(1.0f, 0.88f, 0.44f), outlineSize: 4);
		obBox.AddChild(_lblOnsetBannerTitle);
		_lblOnsetBannerSub = MakeOutlinedSubtitleLabel(13, new Color(0.98f, 0.94f, 0.88f), outlineSize: 3);
		obBox.AddChild(_lblOnsetBannerSub);

		// ==================== 8. 死亡传火 3.5s 半透明金红横幅（位于告警带下方，永不重叠） ====================
		var relayCenter = new CenterContainer
		{
			Name = "TorchRelayBanner",
			AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 0f,
			OffsetTop = 166f, OffsetBottom = 252f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_relayCenter = relayCenter;
		parentCanvas.AddChild(relayCenter);

		_torchRelayPanel = new PanelContainer
		{
			Visible = false,
			CustomMinimumSize = new Vector2(560f, 0f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_torchRelayPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.24f, 0.05f, 0.03f, 0.84f), new Color(1.0f, 0.64f, 0.18f, 0.94f), 12, 26, 9));
		relayCenter.AddChild(_torchRelayPanel);

		var relayBox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
		relayBox.AddThemeConstantOverride("separation", 2);
		_torchRelayPanel.AddChild(relayBox);

		_lblTorchRelayTitle = MakeOutlinedSubtitleLabel(18, new Color(1.0f, 0.86f, 0.36f), outlineSize: 4);
		relayBox.AddChild(_lblTorchRelayTitle);
		_lblTorchRelaySub = MakeOutlinedSubtitleLabel(13, new Color(0.98f, 0.94f, 0.88f), outlineSize: 3);
		relayBox.AddChild(_lblTorchRelaySub);
		_lblTorchRelayBio = MakeOutlinedSubtitleLabel(11, new Color(1.0f, 0.82f, 0.66f), outlineSize: 2);
		_lblTorchRelayBio.Visible = false;
		relayBox.AddChild(_lblTorchRelayBio);

		// ==================== 8.5 跨代遗物唤醒 5s 特写浮窗卡片（纯 2D Control，位于传火带下方，720p/1080p 严格零重叠） ====================
		var relicCenter = new CenterContainer
		{
			Name = "RelicAwakeningBanner",
			AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = 0f, AnchorBottom = 0f,
			OffsetTop = 260f, OffsetBottom = 342f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_relicAwakenCenter = relicCenter;
		parentCanvas.AddChild(relicCenter);

		_relicAwakenPanel = new PanelContainer
		{
			Visible = false,
			CustomMinimumSize = new Vector2(540f, 0f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_relicAwakenPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.04f, 0.12f, 0.18f, 0.88f), new Color(0.38f, 0.90f, 0.82f, 0.94f), 12, 24, 9));
		relicCenter.AddChild(_relicAwakenPanel);

		var relicBox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
		relicBox.AddThemeConstantOverride("separation", 3);
		_relicAwakenPanel.AddChild(relicBox);

		_lblRelicAwakenTitle = MakeOutlinedSubtitleLabel(17, new Color(0.56f, 0.98f, 0.88f), outlineSize: 3);
		relicBox.AddChild(_lblRelicAwakenTitle);
		_lblRelicAwakenSub = MakeOutlinedSubtitleLabel(12, new Color(0.92f, 0.96f, 1.0f), outlineSize: 2);
		_lblRelicAwakenSub.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		relicBox.AddChild(_lblRelicAwakenSub);

		// ==================== 9. 开局 4.5s 主角定妆卡（中下部，避开顶栏/地标/水印） ====================
		var openingCenter = new CenterContainer
		{
			Name = "PovOpeningCard",
			AnchorLeft = 0f, AnchorRight = 1f, AnchorTop = 0.56f, AnchorBottom = 0.78f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_openingCenter = openingCenter;
		parentCanvas.AddChild(openingCenter);

		_povOpeningPanel = new PanelContainer
		{
			Visible = false,
			CustomMinimumSize = new Vector2(560f, 0f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_povOpeningPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.08f, 0.06f, 0.04f, 0.84f), new Color(1.0f, 0.72f, 0.24f, 0.92f), 14, 30, 14));
		openingCenter.AddChild(_povOpeningPanel);

		var openBox = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
		openBox.AddThemeConstantOverride("separation", 4);
		_povOpeningPanel.AddChild(openBox);

		_lblPovOpeningTitle = MakeOutlinedSubtitleLabel(22, new Color(1.0f, 0.88f, 0.42f), outlineSize: 4);
		openBox.AddChild(_lblPovOpeningTitle);
		_lblPovOpeningSub = MakeOutlinedSubtitleLabel(14, new Color(0.96f, 0.96f, 0.94f), outlineSize: 3);
		openBox.AddChild(_lblPovOpeningSub);
		_lblPovOpeningInherit = MakeOutlinedSubtitleLabel(12, new Color(1.0f, 0.76f, 0.46f), outlineSize: 2);
		_lblPovOpeningInherit.Visible = false;
		openBox.AddChild(_lblPovOpeningInherit);

		// ==================== 10. 主角专属「内心 OS × 开口发言」高对比深底双轨字幕（显式横条宽度 + ExpandFill + 向上增长，底边留 72px 安全区） ====================
		_povDualSubAnchor = new VBoxContainer
		{
			Name = "PovDualSubtitle",
			Visible = false,
			AnchorLeft = 0.5f, AnchorRight = 0.5f, AnchorTop = 1f, AnchorBottom = 1f,
			OffsetLeft = -460f, OffsetRight = 460f, OffsetTop = -176f, OffsetBottom = -72f,
			GrowHorizontal = Control.GrowDirection.Both,
			GrowVertical = Control.GrowDirection.Begin,
			Alignment = BoxContainer.AlignmentMode.End,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_root.AddChild(_povDualSubAnchor);

		_povDualSubPanel = new PanelContainer
		{
			CustomMinimumSize = new Vector2(920f, 0f),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			GrowHorizontal = Control.GrowDirection.Both,
			GrowVertical = Control.GrowDirection.Begin,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_povDualSubPanel.AddThemeStyleboxOverride("panel", MakeGlassStyle(new Color(0.03f, 0.05f, 0.08f, 0.88f), new Color(0.45f, 0.72f, 0.96f, 0.58f), 10, 16, 8));
		_povDualSubAnchor.AddChild(_povDualSubPanel);

		_povSubVBox = new VBoxContainer
		{
			CustomMinimumSize = new Vector2(888f, 0f),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_povSubVBox.AddThemeConstantOverride("separation", 3);
		_povDualSubPanel.AddChild(_povSubVBox);

		_lblPovDualMono = MakeOutlinedSubtitleLabel(18, new Color(1.0f, 0.88f, 0.50f, 0.98f), outlineSize: 4);
		_lblPovDualMono.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_lblPovDualMono.CustomMinimumSize = new Vector2(888f, 0f);
		_lblPovDualMono.MaxLinesVisible = 2;
		_lblPovDualMono.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
		_povSubVBox.AddChild(_lblPovDualMono);
		_lblPovDualSpeech = MakeOutlinedSubtitleLabel(20, Colors.White, outlineSize: 4);
		_lblPovDualSpeech.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_lblPovDualSpeech.CustomMinimumSize = new Vector2(888f, 0f);
		_lblPovDualSpeech.MaxLinesVisible = 2;
		_lblPovDualSpeech.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
		_povSubVBox.AddChild(_lblPovDualSpeech);
		_lblPovDualExchange = MakeOutlinedSubtitleLabel(14, new Color(1.0f, 0.76f, 0.44f, 0.98f), outlineSize: 3);
		_lblPovDualExchange.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_lblPovDualExchange.CustomMinimumSize = new Vector2(888f, 0f);
		_lblPovDualExchange.Visible = false;
		_lblPovDualExchange.AutowrapMode = TextServer.AutowrapMode.Off;
		_lblPovDualExchange.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
		_povSubVBox.AddChild(_lblPovDualExchange);

		ApplyResponsiveLayout(1920f);
	}

	/// <summary>
	/// 720p（1280×720，<=1400 宽）与 1080p（1920×1080）双分辨率精确自适应，保证所有 HUD 组件严格 0 像素重叠
	/// </summary>
	private void ApplyResponsiveLayout(float viewportWidth)
	{
		bool compact = viewportWidth <= 1400f;
		if (_layoutInitialized && compact == _lastCompact720) return;
		_layoutInitialized = true;
		_lastCompact720 = compact;

		if (compact)
		{
			// 顶部居中记分牌高对比大字紧凑布局（720p 下容纳「灾变进行中 · 剩 MM:SS」仍与左右卡片零重叠，高度 46px）
			_pkTugBar.CustomMinimumSize = new Vector2(360f, 5f);
			_scoreRow.AddThemeConstantOverride("separation", 7);
			_lblDisaster.AddThemeFontSizeOverride("font_size", 14);
			_lblCountdown.AddThemeFontSizeOverride("font_size", 15);
			_lblAlive.AddThemeFontSizeOverride("font_size", 13);
			_lblClueLabel.AddThemeFontSizeOverride("font_size", 13);
			_lblHelipad.AddThemeFontSizeOverride("font_size", 13);

			// 左上火种档案卡（X=14..326, Y=10..258），与顶部居中状态条保持净空
			_leftTopAnchorRef.OffsetLeft = 14f;
			_leftTopAnchorRef.OffsetRight = 326f;
			_leftTopAnchorRef.OffsetBottom = 258f;
			_dirPanel.CustomMinimumSize = new Vector2(204f, 0f);
			_torchCardPanel.CustomMinimumSize = new Vector2(240f, 0f);

			// 左中 Killfeed（X=14..326），位于左上档案卡与左下口令卡（Y=410）之间
			_feedVBox.OffsetLeft = 14f;
			_feedVBox.OffsetRight = 326f;
			_feedVBox.OffsetTop = _torchCardPanel.Visible ? 266f : 96f;
			_feedVBox.OffsetBottom = 404f;

			// 左下口令卡上移至 Y=410..648（底边留出 72px 安全区避开 YouTube 左下控制栏）
			_leftBottomRef.OffsetLeft = 14f;
			_leftBottomRef.OffsetRight = 320f;
			_leftBottomRef.OffsetTop = -310f;
			_leftBottomRef.OffsetBottom = -72f;
			_flipPanel.CustomMinimumSize = new Vector2(256f, 0f);
			_lblComplianceClockRef.OffsetLeft = 14f;
			_lblComplianceClockRef.OffsetRight = 304f;

			// 底部高对比双轨字幕（1280 宽下固定 680px 横条，X=344..1024，避开左侧口令卡 X=320 与右侧头像/气泡区 X=1044，底边距 72px 且向上增长）
			const float subW720 = 680f;
			const float subInner720 = subW720 - 32f; // 减去左右各 16px 内边距 = 648px
			_povDualSubAnchor.AnchorLeft = 0f;
			_povDualSubAnchor.AnchorRight = 1f;
			_povDualSubAnchor.OffsetLeft = 344f;
			_povDualSubAnchor.OffsetRight = -256f;
			_povDualSubAnchor.OffsetTop = -176f;
			_povDualSubAnchor.OffsetBottom = -72f;
			_povDualSubPanel.CustomMinimumSize = new Vector2(subW720, 0f);
			_povSubVBox.CustomMinimumSize = new Vector2(subInner720, 0f);
			_lblPovDualMono.AddThemeFontSizeOverride("font_size", 18);
			_lblPovDualSpeech.AddThemeFontSizeOverride("font_size", 20);
			_lblPovDualExchange.AddThemeFontSizeOverride("font_size", 14);
			_lblPovDualMono.CustomMinimumSize = new Vector2(subInner720, 0f);
			_lblPovDualSpeech.CustomMinimumSize = new Vector2(subInner720, 0f);
			_lblPovDualExchange.CustomMinimumSize = new Vector2(subInner720, 0f);

			// 底部警报/目击字幕与双轨字幕严格上下分层零重叠（X=344..1024，宽 680px，底边距 184px >= 74px，向上增长）
			_narrationAnchor.AnchorLeft = 0f;
			_narrationAnchor.AnchorRight = 1f;
			_narrationAnchor.OffsetLeft = 344f;
			_narrationAnchor.OffsetRight = -256f;
			_narrationAnchor.OffsetTop = -260f;
			_narrationAnchor.OffsetBottom = -184f;
			_narrationPanel.CustomMinimumSize = new Vector2(subW720, 0f);
			_narrationVBox.CustomMinimumSize = new Vector2(subInner720, 0f);
			_lblNarration.CustomMinimumSize = new Vector2(subInner720, 0f);
			_lblSubtitleMain.CustomMinimumSize = new Vector2(subInner720, 0f);
			_lblSubtitleSubEn.CustomMinimumSize = new Vector2(subInner720, 0f);

			// 中路横幅与开局定妆卡（X=348..1040，避开左上档案卡与右侧头像列）
			_onsetCenter.OffsetLeft = 348f;
			_onsetCenter.OffsetRight = -240f;
			_onsetCenter.OffsetTop = 82f;
			_onsetCenter.OffsetBottom = 152f;
			_relayCenter.OffsetLeft = 348f;
			_relayCenter.OffsetRight = -240f;
			_relayCenter.OffsetTop = 160f;
			_relayCenter.OffsetBottom = 248f;
			_relicAwakenCenter.OffsetLeft = 348f;
			_relicAwakenCenter.OffsetRight = -240f;
			_relicAwakenCenter.OffsetTop = 256f;
			_relicAwakenCenter.OffsetBottom = 340f;
			_relicAwakenPanel.CustomMinimumSize = new Vector2(460f, 0f);
			_openingCenter.OffsetLeft = 348f;
			_openingCenter.OffsetRight = -240f;
			_torchRelayPanel.CustomMinimumSize = new Vector2(460f, 0f);
			_povOpeningPanel.CustomMinimumSize = new Vector2(480f, 0f);
		}
		else
		{
			_pkTugBar.CustomMinimumSize = new Vector2(460f, 5f);
			_scoreRow.AddThemeConstantOverride("separation", 12);
			_lblDisaster.AddThemeFontSizeOverride("font_size", 16);
			_lblCountdown.AddThemeFontSizeOverride("font_size", 19);
			_lblAlive.AddThemeFontSizeOverride("font_size", 15);
			_lblClueLabel.AddThemeFontSizeOverride("font_size", 15);
			_lblHelipad.AddThemeFontSizeOverride("font_size", 15);

			_leftTopAnchorRef.OffsetLeft = 14f;
			_leftTopAnchorRef.OffsetRight = 400f;
			_leftTopAnchorRef.OffsetBottom = 276f;
			_dirPanel.CustomMinimumSize = new Vector2(224f, 0f);
			_torchCardPanel.CustomMinimumSize = new Vector2(268f, 0f);

			_feedVBox.OffsetLeft = 14f;
			_feedVBox.OffsetRight = 560f;
			_feedVBox.OffsetTop = _torchCardPanel.Visible ? 284f : 96f;
			_feedVBox.OffsetBottom = 460f;

			_leftBottomRef.OffsetLeft = 18f;
			_leftBottomRef.OffsetRight = 400f;
			_leftBottomRef.OffsetTop = -316f;
			_leftBottomRef.OffsetBottom = -72f;
			_flipPanel.CustomMinimumSize = new Vector2(276f, 0f);
			_lblComplianceClockRef.OffsetLeft = 18f;
			_lblComplianceClockRef.OffsetRight = 400f;

			// 1920 宽下居中 920px 横条（X=500..1420），底边留出 72px 安全区且向上增长
			const float subW1080 = 920f;
			const float subInner1080 = subW1080 - 32f; // 减去左右各 16px 内边距 = 888px
			_povDualSubAnchor.AnchorLeft = 0.5f;
			_povDualSubAnchor.AnchorRight = 0.5f;
			_povDualSubAnchor.OffsetLeft = -460f;
			_povDualSubAnchor.OffsetRight = 460f;
			_povDualSubAnchor.OffsetTop = -190f;
			_povDualSubAnchor.OffsetBottom = -72f;
			_povDualSubPanel.CustomMinimumSize = new Vector2(subW1080, 0f);
			_povSubVBox.CustomMinimumSize = new Vector2(subInner1080, 0f);
			_lblPovDualMono.AddThemeFontSizeOverride("font_size", 18);
			_lblPovDualSpeech.AddThemeFontSizeOverride("font_size", 22);
			_lblPovDualExchange.AddThemeFontSizeOverride("font_size", 15);
			_lblPovDualMono.CustomMinimumSize = new Vector2(subInner1080, 0f);
			_lblPovDualSpeech.CustomMinimumSize = new Vector2(subInner1080, 0f);
			_lblPovDualExchange.CustomMinimumSize = new Vector2(subInner1080, 0f);

			_narrationAnchor.AnchorLeft = 0.5f;
			_narrationAnchor.AnchorRight = 0.5f;
			_narrationAnchor.OffsetLeft = -460f;
			_narrationAnchor.OffsetRight = 460f;
			_narrationAnchor.OffsetTop = -276f;
			_narrationAnchor.OffsetBottom = -198f;
			_narrationPanel.CustomMinimumSize = new Vector2(subW1080, 0f);
			_narrationVBox.CustomMinimumSize = new Vector2(subInner1080, 0f);
			_lblNarration.CustomMinimumSize = new Vector2(subInner1080, 0f);
			_lblSubtitleMain.CustomMinimumSize = new Vector2(subInner1080, 0f);
			_lblSubtitleSubEn.CustomMinimumSize = new Vector2(subInner1080, 0f);

			_onsetCenter.OffsetLeft = 460f;
			_onsetCenter.OffsetRight = -420f;
			_onsetCenter.OffsetTop = 86f;
			_onsetCenter.OffsetBottom = 158f;
			_relayCenter.OffsetLeft = 460f;
			_relayCenter.OffsetRight = -420f;
			_relayCenter.OffsetTop = 166f;
			_relayCenter.OffsetBottom = 252f;
			_relicAwakenCenter.OffsetLeft = 460f;
			_relicAwakenCenter.OffsetRight = -420f;
			_relicAwakenCenter.OffsetTop = 262f;
			_relicAwakenCenter.OffsetBottom = 348f;
			_relicAwakenPanel.CustomMinimumSize = new Vector2(540f, 0f);
			_openingCenter.OffsetLeft = 460f;
			_openingCenter.OffsetRight = -420f;
			_torchRelayPanel.CustomMinimumSize = new Vector2(560f, 0f);
			_povOpeningPanel.CustomMinimumSize = new Vector2(560f, 0f);
		}
	}

	public void UpdateTorchProtagonistCard(
		bool visible,
		int generation,
		string archetypeTag,
		string name,
		float healthRatio,
		float foodDays,
		string intentTag,
		string inheritedFrom,
		Core.Simulation.Narrative.ArcStage stage = Core.Simulation.Narrative.ArcStage.Arrival,
		string bondsSummary = "",
		string goalLine = "")
	{
		_torchCardPanel.Visible = visible;
		// 动态下移左中 Killfeed，彻底杜绝与档案卡/Toast 发生重叠（任何分辨率 0 像素重合）
		_feedVBox.OffsetTop = visible ? (_lastCompact720 ? 266f : 284f) : (_lastCompact720 ? 96f : 96f);
		if (!visible) return;
		string safeIntent = string.IsNullOrWhiteSpace(intentTag) ? string.Empty : $" [{intentTag}]";
		_lblTorchHeader.Text = CleanUnsupportedGlyphs($"第{Math.Max(1, generation)}代·{archetypeTag} {name}{safeIntent}");
		string inheritSuffix = string.IsNullOrWhiteSpace(inheritedFrom) ? string.Empty : $" · 承自:{inheritedFrom}";
		_lblTorchMeta.Text = CleanUnsupportedGlyphs($"血{Math.Clamp(healthRatio, 0f, 1f) * 100f:F0}% · 粮{MathF.Max(0f, foodDays):F1}天{inheritSuffix}");
		_lblTorchGoal.Text = CleanUnsupportedGlyphs(string.IsNullOrWhiteSpace(goalLine) ? "目标：审视局势待机" : $"目标：{goalLine}");

		string s0 = stage >= Core.Simulation.Narrative.ArcStage.Arrival ? "●" : "○";
		string s1 = stage >= Core.Simulation.Narrative.ArcStage.Catalyst ? "●" : "○";
		string s2 = stage >= Core.Simulation.Narrative.ArcStage.TurningPoint ? "●" : "○";
		string s3 = stage >= Core.Simulation.Narrative.ArcStage.Climax ? "●" : "○";
		_lblTorchArcTrack.Text = $"初临{s0}—{s1}触动—{s2}蜕变—{s3}终局";

		bool hasBonds = !string.IsNullOrWhiteSpace(bondsSummary);
		_lblTorchBonds.Visible = hasBonds;
		if (hasBonds) _lblTorchBonds.Text = CleanUnsupportedGlyphs(bondsSummary);
	}

	public void ShowPovOpeningCard(int generation, string name, string archetypeName, string traitTag, string initialGoal, string inheritedFrom)
	{
		_povOpeningRemainSec = PovOpeningDurationSec;
		_lblPovOpeningTitle.Text = CleanUnsupportedGlyphs($"本局灵魂宿主：{name}（{archetypeName}） · 第{Math.Max(1, generation)}代火种");
		_lblPovOpeningSub.Text = CleanUnsupportedGlyphs($"性格标签：{traitTag} ｜ 初始倾向：{initialGoal}");
		bool hasInherit = !string.IsNullOrWhiteSpace(inheritedFrom);
		_lblPovOpeningInherit.Visible = hasInherit;
		if (hasInherit) _lblPovOpeningInherit.Text = CleanUnsupportedGlyphs($"承自：{inheritedFrom} 的火种遗念");
		_povOpeningPanel.Modulate = Colors.White;
		_povOpeningPanel.Visible = true;
	}

	public void ShowPovArcToast(string title, string summary, string deltaText)
	{
		_arcToastRemainSec = ArcToastDurationSec;
		string dSuffix = string.IsNullOrWhiteSpace(deltaText) ? string.Empty : $"，{deltaText}";
		_lblArcToast.Text = CleanUnsupportedGlyphs($"{title}：{summary}{dSuffix}");
		_arcToastPanel.Modulate = Colors.White;
		_arcToastPanel.Visible = true;
	}

	public void UpdatePovDualSubtitle(bool visible, string monologue, string speech)
	{
		if (!visible || (string.IsNullOrWhiteSpace(monologue) && string.IsNullOrWhiteSpace(speech)))
		{
			_povDualSubRemainSec = 0f;
			_povSpeechSubRemainSec = 0f;
			_povShowingLlmSubtitle = false;
			_povDualSubAnchor.Visible = false;
			return;
		}
		_povShowingLlmSubtitle = true;
		// 真 LLM 内心 OS 长驻 14.0s，开口发言 6.5s 后柔和收起，强化主角内心戏连贯沉浸感！
		_povDualSubRemainSec = 14.0f;
		_povSpeechSubRemainSec = string.IsNullOrWhiteSpace(speech) ? 0f : 6.5f;
		_lblPovDualMono.Visible = !string.IsNullOrWhiteSpace(monologue);
		_lblPovDualMono.Text = CleanUnsupportedGlyphs($"[内心] {monologue}");
		_lblPovDualSpeech.Visible = !string.IsNullOrWhiteSpace(speech);
		_lblPovDualSpeech.Text = CleanUnsupportedGlyphs($"[开口] {speech}");
		_lblPovDualSpeech.Modulate = Colors.White;
		_povDualSubAnchor.Modulate = Colors.White;
		_povDualSubAnchor.Visible = _povOpeningRemainSec <= 0.01f;
	}

	/// <summary>
	/// 更新主角「最近对手戏」保留行（单行省略号截断，调用方需先经 BroadcastContentGuard 清洗）
	/// </summary>
	public void UpdatePovExchangeLine(string line)
	{
		if (string.IsNullOrWhiteSpace(line)) return;
		string clean = line.Replace('\r', ' ').Replace('\n', ' ').Trim();
		if (clean.Length > 44) clean = clean[..43] + "…";
		_povExchangeRemainSec = 18.0f;
		_lblPovDualExchange.Text = CleanUnsupportedGlyphs(clean);
		_lblPovDualExchange.Modulate = Colors.White;
		_lblPovDualExchange.Visible = true;
		if (_povOpeningRemainSec <= 0.01f)
			_povDualSubAnchor.Visible = true;
	}

	/// <summary>
	/// 诚实客观状态心声保底（仅在真 LLM 独白未在播时显示真实物理处境，绝不伪造 AI 台词）
	/// </summary>
	public void UpdatePovStateSubtitle(string statusLine)
	{
		_povLastStatusLine = statusLine ?? string.Empty;
		if (HasActivePovLlmSubtitle) return;
		if (string.IsNullOrWhiteSpace(statusLine))
		{
			if (_povExchangeRemainSec <= 0.01f)
				_povDualSubAnchor.Visible = false;
			else
				_lblPovDualMono.Visible = false;
			return;
		}
		_povShowingLlmSubtitle = false;
		_lblPovDualMono.Visible = true;
		_lblPovDualMono.Text = CleanUnsupportedGlyphs(statusLine);
		_lblPovDualSpeech.Visible = false;
		_povDualSubAnchor.Modulate = new Color(1f, 1f, 1f, 0.78f);
		_povDualSubAnchor.Visible = _povOpeningRemainSec <= 0.01f;
	}

	public void ShowTorchRelayBanner(int fromGen, string fromName, int toGen, string toName, string emberMessage, string arcTitle = "", string bioSummary = "")
	{
		_torchRelayRemainSec = TorchRelayBannerDurationSec;
		string titleSuffix = string.IsNullOrWhiteSpace(arcTitle) ? string.Empty : $"【{arcTitle}】";
		_lblTorchRelayTitle.Text = CleanUnsupportedGlyphs($"火种相传 · 第{fromGen}代 [{fromName}]{titleSuffix} 倒下 → 第{toGen}代 [{toName}] 接棒");
		_lblTorchRelaySub.Text = string.IsNullOrWhiteSpace(emberMessage) ? "薪火未灭，接棒前行" : CleanUnsupportedGlyphs($"「{emberMessage}」");
		bool hasBio = !string.IsNullOrWhiteSpace(bioSummary);
		_lblTorchRelayBio.Visible = hasBio;
		if (hasBio) _lblTorchRelayBio.Text = CleanUnsupportedGlyphs(bioSummary);
		_torchRelayPanel.Modulate = Colors.White;
		_torchRelayPanel.Visible = true;
	}

	/// <summary>
	/// 展示 5 秒「第 N 代遗物已唤醒」浮窗卡片（调用前应经 BroadcastContentGuard 清洗）。
	/// </summary>
	public void ShowRelicAwakeningBanner(RelicAwakeningBanner banner)
	{
		if (banner == null) return;
		_relicAwakenTotalSec = MathF.Max(1.5f, banner.DisplayDurationSec);
		_relicAwakenRemainSec = _relicAwakenTotalSec;
		_lblRelicAwakenTitle.Text = CleanUnsupportedGlyphs($"第{banner.SourceGeneration}代遗物已唤醒 · [{banner.CarrierLabel}]");
		_lblRelicAwakenSub.Text = CleanUnsupportedGlyphs($"发现者：{banner.DiscovererName} ｜ 「{banner.SummaryText}」");
		_relicAwakenPanel.Modulate = new Color(1f, 1f, 1f, 0.2f);
		_relicAwakenPanel.Visible = true;
	}

	public void ShowOnsetBanner(Core.Simulation.Disasters.DisasterOnsetPlan plan)
	{
		ShowStoryAlertBanner(plan.TitleText, plan.SubtitleText, isPositive: plan.IsMitigated, durationSec: 3.2f);
	}

	/// <summary>
	/// 复用既有中上告警标题带槽位展示方案 B 剧情建筑短标题带（确保 720p/1080p 严格 0 像素重叠）
	/// </summary>
	public void ShowStoryAlertBanner(string title, string subtitle, bool isPositive = false, float durationSec = 2.6f)
	{
		_onsetBannerRemainSec = MathF.Max(1.6f, durationSec);
		_onsetBannerStyle.BgColor = isPositive ? new Color(0.04f, 0.14f, 0.28f, 0.80f) : new Color(0.28f, 0.04f, 0.04f, 0.80f);
		_onsetBannerStyle.BorderColor = isPositive ? new Color(0.42f, 0.86f, 1.0f, 0.92f) : new Color(1.0f, 0.76f, 0.28f, 0.92f);
		_lblOnsetBannerTitle.AddThemeColorOverride("font_color", isPositive ? new Color(0.68f, 0.94f, 1.0f) : new Color(1.0f, 0.86f, 0.36f));
		_lblOnsetBannerTitle.Text = CleanUnsupportedGlyphs(title);
		_lblOnsetBannerSub.Text = CleanUnsupportedGlyphs(subtitle);
		_onsetBannerPanel.Visible = true;
	}

	public void ShowImpactWitnessSubtitle34(string speakerName, string line)
	{
		_witnessSubtitleRemainSec = 5.2f;
		_lblSubtitleMain.AddThemeFontSizeOverride("font_size", 34);
		_lblSubtitleMain.Text = $"{speakerName}：{line}";
		_lblSubtitleMain.Visible = true;
		_narrationPanel.Visible = true;
	}

	public void UpdateOnsetOverlay(float dtSec, bool inOnsetCinematic)
	{
		// 演出期间临时淡出左右次要小卡，让微缩战场登场运镜满屏呼吸；结束后平滑复原
		float targetAlpha = inOnsetCinematic ? 0.08f : 1.0f;
		_sideCardAlpha = Mathf.Lerp(_sideCardAlpha, targetAlpha, Math.Clamp(dtSec * 6.0f, 0.05f, 1f));
		if (_leftTopSideGroup != null) _leftTopSideGroup.Modulate = new Color(1f, 1f, 1f, _sideCardAlpha);
		if (_leftBottomSideGroup != null) _leftBottomSideGroup.Modulate = new Color(1f, 1f, 1f, _sideCardAlpha);

		if (_onsetBannerRemainSec > 0f)
		{
			_onsetBannerRemainSec = MathF.Max(0f, _onsetBannerRemainSec - dtSec);
			float a = _onsetBannerRemainSec < 0.6f ? _onsetBannerRemainSec / 0.6f : 1f;
			_onsetBannerPanel.Modulate = new Color(1f, 1f, 1f, a);
			_onsetBannerPanel.Visible = _onsetBannerRemainSec > 0.01f;
		}

		if (_witnessSubtitleRemainSec > 0f)
		{
			_witnessSubtitleRemainSec = MathF.Max(0f, _witnessSubtitleRemainSec - dtSec);
			if (_witnessSubtitleRemainSec <= 0.01f)
			{
				_lblSubtitleMain.Visible = false;
				_lblSubtitleMain.AddThemeFontSizeOverride("font_size", 20);
				_narrationPanel.Visible = _lblNarration.Visible;
			}
		}
	}

	public void Reset()
	{
		_flipTimerSec = 0f;
		_flipPageIndex = 0;
		_activeNarration = string.Empty;
		_activeNarrationEn = string.Empty;
		_lblNarration.Text = string.Empty;
		_lblSubtitleMain.Text = string.Empty;
		_lblSubtitleSubEn.Visible = false;
		_narrationPanel.Visible = false;
		_milestoneRemainSec = 0f;
		_milestoneTotalSec = 0f;
		_milestoneIsGrand = false;
		_isFinaleAutoNextActive = false;
		_finaleBaseSubText = string.Empty;
		_milestoneCenter.Visible = false;
		_onsetBannerRemainSec = 0f;
		_onsetBannerPanel.Visible = false;
		_witnessSubtitleRemainSec = 0f;
		_torchRelayRemainSec = 0f;
		_torchRelayPanel.Visible = false;
		_relicAwakenRemainSec = 0f;
		_relicAwakenPanel.Visible = false;
		_torchCardPanel.Visible = false;
		_arcToastRemainSec = 0f;
		_arcToastPanel.Visible = false;
		_povOpeningRemainSec = 0f;
		_povOpeningPanel.Visible = false;
		_povDualSubRemainSec = 0f;
		_povSpeechSubRemainSec = 0f;
		_povExchangeRemainSec = 0f;
		_povShowingLlmSubtitle = false;
		_povLastStatusLine = string.Empty;
		_lastSolvedSteps = -1;
		_cluePulseRemainSec = 0f;
		_lblPovDualExchange.Text = string.Empty;
		_lblPovDualExchange.Visible = false;
		_povDualSubAnchor.Visible = false;
		_feedVBox.OffsetTop = 94f;
		_sideCardAlpha = 1.0f;
		if (_leftTopSideGroup != null) _leftTopSideGroup.Modulate = Colors.White;
		if (_leftBottomSideGroup != null) _leftBottomSideGroup.Modulate = Colors.White;
		_avatarStrip.Reset();
		for (int i = 0; i < _killfeed.Length; i++)
		{
			_killfeed[i].RemainingSec = 0f;
			_killfeed[i].Panel.Visible = false;
		}
	}

	/// <summary>
	/// 弹出屏幕正中线索突破 / 全城大捷电影感文字特写（无阻塞、鼠标穿透，大捷优先级更高不被单步覆盖）
	/// </summary>
	public void ShowCenterMilestone(bool isGrandVictory, int solvedCount, int totalCount, string title, string solverOrSub)
	{
		if (!isGrandVictory && _milestoneIsGrand && _milestoneRemainSec > 0.2f)
			return;

		_milestoneIsGrand = isGrandVictory;
		_milestoneTotalSec = isGrandVictory ? 11.0f : 4.8f;
		_milestoneRemainSec = _milestoneTotalSec;

		if (isGrandVictory)
		{
			_milestoneCard.CustomMinimumSize = new Vector2(680f, 0f);
			_milestoneCard.AddThemeStyleboxOverride("panel", MakeGlassStyle(
				new Color(0.08f, 0.06f, 0.02f, 0.86f),
				new Color(1.0f, 0.84f, 0.28f, 0.96f),
				16, 44, 24));
			_milestoneTopLine.Color = new Color(1.0f, 0.86f, 0.28f, 0.95f);
			_milestoneBottomLine.Color = new Color(0.32f, 0.94f, 0.72f, 0.92f);
			_lblMilestoneKicker.Text = $"DISASTER AVERTED · 全城奇迹大捷 ({solvedCount}/{totalCount})";
			_lblMilestoneKicker.AddThemeColorOverride("font_color", new Color(1.0f, 0.88f, 0.36f));
			_lblMilestoneTitle.Text = "危机彻底化解！全城获救";
			_lblMilestoneTitle.AddThemeFontSizeOverride("font_size", 42);
			_lblMilestoneTitle.AddThemeColorOverride("font_color", new Color(1.0f, 0.95f, 0.68f));
			_lblMilestoneSub.Text = CleanUnsupportedGlyphs($"《{title}》全部攻克 · {solverOrSub}");
			_lblMilestoneSub.AddThemeColorOverride("font_color", new Color(0.88f, 0.98f, 0.92f));
		}
		else
		{
			_milestoneCard.CustomMinimumSize = new Vector2(560f, 0f);
			_milestoneCard.AddThemeStyleboxOverride("panel", MakeGlassStyle(
				new Color(0.04f, 0.09f, 0.16f, 0.82f),
				new Color(0.34f, 0.90f, 1.0f, 0.88f),
				14, 34, 18));
			_milestoneTopLine.Color = new Color(0.34f, 0.90f, 1.0f, 0.88f);
			_milestoneBottomLine.Color = new Color(1.0f, 0.82f, 0.30f, 0.82f);
			_lblMilestoneKicker.Text = $"CLUE CLEARED · 线索突破 ({solvedCount}/{totalCount})";
			_lblMilestoneKicker.AddThemeColorOverride("font_color", new Color(0.46f, 0.92f, 1.0f));
			_lblMilestoneTitle.Text = CleanUnsupportedGlyphs($"【{title}】已攻克！");
			_lblMilestoneTitle.AddThemeFontSizeOverride("font_size", 32);
			_lblMilestoneTitle.AddThemeColorOverride("font_color", new Color(1.0f, 0.98f, 0.90f));
			_lblMilestoneSub.Text = CleanUnsupportedGlyphs($"由 {solverOrSub} 率先破解 · 全城士气大振");
			_lblMilestoneSub.AddThemeColorOverride("font_color", new Color(0.90f, 0.95f, 1.0f));
		}

		_milestoneCenter.Visible = true;
		_milestoneCard.PivotOffset = _milestoneCard.Size * 0.5f;
		_milestoneCenter.Modulate = new Color(1f, 1f, 1f, 1f);
		_milestoneCard.Scale = new Vector2(0.86f, 0.86f);
	}

	/// <summary>
	/// 24h 无人值守直播专用：全结局（胜利/失败/全灭）动态落幕结算横幅，含实时自动下一局倒计时（无阻塞、零静态弹窗）
	/// </summary>
	public void ShowFinaleAutoNextOverlay(bool isVictory, string kickerText, string titleText, string summarySubText, float durationSec)
	{
		_milestoneIsGrand = true;
		_isFinaleAutoNextActive = true;
		_milestoneTotalSec = MathF.Max(2.0f, durationSec);
		_milestoneRemainSec = _milestoneTotalSec;
		_finaleBaseSubText = CleanUnsupportedGlyphs(summarySubText);

		_milestoneCard.CustomMinimumSize = new Vector2(720f, 0f);
		if (isVictory)
		{
			_milestoneCard.AddThemeStyleboxOverride("panel", MakeGlassStyle(
				new Color(0.06f, 0.08f, 0.03f, 0.84f),
				new Color(1.0f, 0.84f, 0.28f, 0.96f),
				16, 40, 22));
			_milestoneTopLine.Color = new Color(1.0f, 0.86f, 0.28f, 0.95f);
			_milestoneBottomLine.Color = new Color(0.32f, 0.94f, 0.72f, 0.92f);
			_lblMilestoneKicker.AddThemeColorOverride("font_color", new Color(1.0f, 0.88f, 0.36f));
			_lblMilestoneTitle.AddThemeColorOverride("font_color", new Color(1.0f, 0.96f, 0.72f));
		}
		else
		{
			_milestoneCard.AddThemeStyleboxOverride("panel", MakeGlassStyle(
				new Color(0.14f, 0.03f, 0.04f, 0.84f),
				new Color(1.0f, 0.38f, 0.32f, 0.94f),
				16, 40, 22));
			_milestoneTopLine.Color = new Color(1.0f, 0.36f, 0.30f, 0.95f);
			_milestoneBottomLine.Color = new Color(1.0f, 0.72f, 0.28f, 0.88f);
			_lblMilestoneKicker.AddThemeColorOverride("font_color", new Color(1.0f, 0.56f, 0.48f));
			_lblMilestoneTitle.AddThemeColorOverride("font_color", new Color(1.0f, 0.90f, 0.86f));
		}

		_lblMilestoneKicker.Text = CleanUnsupportedGlyphs(kickerText);
		_lblMilestoneTitle.Text = CleanUnsupportedGlyphs(titleText);
		_lblMilestoneTitle.AddThemeFontSizeOverride("font_size", 38);
		_lblMilestoneSub.AddThemeColorOverride("font_color", new Color(0.92f, 0.96f, 1.0f));
		_lblMilestoneSub.Text = $"{_finaleBaseSubText} · {MathF.Ceiling(durationSec):0}秒后自动进入下一场灾难";
		if (_btnStayForReview != null)
			_btnStayForReview.Visible = true;

		_milestoneCenter.Visible = true;
		_milestoneCard.PivotOffset = _milestoneCard.Size * 0.5f;
		_milestoneCenter.Modulate = new Color(1f, 1f, 1f, 1f);
		_milestoneCard.Scale = new Vector2(0.88f, 0.88f);
	}

	public void SetOutageBanner(string? text)
	{
		if (_lblOutageBanner == null) return;
		bool show = !string.IsNullOrWhiteSpace(text);
		_lblOutageBanner.Visible = show;
		if (show) _lblOutageBanner.Text = CleanUnsupportedGlyphs(text!);
	}

	public void UpdateFocusIntentBadge(string? shortTwoCharIntent)
	{
		if (_lblFocusIntentChip == null) return;
		bool show = !string.IsNullOrWhiteSpace(shortTwoCharIntent);
		_lblFocusIntentChip.Visible = show;
		if (show) _lblFocusIntentChip.Text = $"[{shortTwoCharIntent}]";
	}

	public void UpdateFinaleCountdownText(float remainSec)
	{
		if (!_isFinaleAutoNextActive || _lblMilestoneSub == null) return;
		int secs = Math.Max(0, (int)MathF.Ceiling(remainSec));
		_lblMilestoneSub.Text = secs > 0
			? $"{_finaleBaseSubText} · {secs}秒后自动进入下一场灾难"
			: $"{_finaleBaseSubText} · 正在加载下一场灾难...";
	}

	/// <summary>
	/// 独立推进屏幕正中特写动画（在纯净观演模式与 F2 科研模式均可顺畅运行）
	/// </summary>
	public void TickMilestoneOverlay(float dtSec)
	{
		if (_milestoneRemainSec <= 0f)
		{
			if (_milestoneCenter.Visible) _milestoneCenter.Visible = false;
			return;
		}

		_milestoneRemainSec = MathF.Max(0f, _milestoneRemainSec - MathF.Max(0f, dtSec));
		float elapsed = _milestoneTotalSec - _milestoneRemainSec;

		// 弹性弹出缩放（0~0.35s 从 0.86 → 1.04 → 1.0，大捷保持微弱呼吸脉冲）
		float scale;
		if (elapsed < 0.18f)
		{
			float t = elapsed / 0.18f;
			scale = Mathf.Lerp(0.84f, 1.04f, 1f - MathF.Pow(1f - t, 3f));
		}
		else if (elapsed < 0.36f)
		{
			float t = (elapsed - 0.18f) / 0.18f;
			scale = Mathf.Lerp(1.04f, 1.0f, t);
		}
		else if (_milestoneIsGrand)
		{
			scale = 1.0f + MathF.Sin(elapsed * 3.4f) * 0.018f;
		}
		else
		{
			scale = 1.0f;
		}
		_milestoneCard.PivotOffset = _milestoneCard.Size * 0.5f;
		_milestoneCard.Scale = new Vector2(scale, scale);

		// 末段 0.75s 平滑淡出
		float alpha = _milestoneRemainSec < 0.75f
			? Mathf.Clamp(_milestoneRemainSec / 0.75f, 0f, 1f)
			: Mathf.Clamp(elapsed / 0.18f, 0f, 1f);
		_milestoneCenter.Modulate = new Color(1f, 1f, 1f, alpha);
		if (_milestoneRemainSec <= 0f)
			_milestoneCenter.Visible = false;
	}

	public void TickTorchRelayBanner(float dtSec)
	{
		float d = MathF.Max(0f, dtSec);
		if (_torchRelayRemainSec > 0f)
		{
			_torchRelayRemainSec = MathF.Max(0f, _torchRelayRemainSec - d);
			float alpha = _torchRelayRemainSec < 0.7f ? Mathf.Clamp(_torchRelayRemainSec / 0.7f, 0f, 1f) : 1f;
			_torchRelayPanel.Modulate = new Color(1f, 1f, 1f, alpha);
			_torchRelayPanel.Visible = _torchRelayRemainSec > 0.01f;
		}
		else if (_torchRelayPanel.Visible)
		{
			_torchRelayPanel.Visible = false;
		}

		if (_relicAwakenRemainSec > 0f)
		{
			_relicAwakenRemainSec = MathF.Max(0f, _relicAwakenRemainSec - d);
			float elapsed = _relicAwakenTotalSec - _relicAwakenRemainSec;
			float fadeIn = Mathf.Clamp(elapsed / 0.25f, 0f, 1f);
			float fadeOut = _relicAwakenRemainSec < 0.70f ? Mathf.Clamp(_relicAwakenRemainSec / 0.70f, 0f, 1f) : 1f;
			_relicAwakenPanel.Modulate = new Color(1f, 1f, 1f, MathF.Min(fadeIn, fadeOut));
			_relicAwakenPanel.Visible = _relicAwakenRemainSec > 0.01f;
		}
		else if (_relicAwakenPanel.Visible)
		{
			_relicAwakenPanel.Visible = false;
		}

		if (_arcToastRemainSec > 0f)
		{
			_arcToastRemainSec = MathF.Max(0f, _arcToastRemainSec - d);
			float alpha = _arcToastRemainSec < 0.55f ? Mathf.Clamp(_arcToastRemainSec / 0.55f, 0f, 1f) : 1f;
			_arcToastPanel.Modulate = new Color(1f, 1f, 1f, alpha);
			_arcToastPanel.Visible = _arcToastRemainSec > 0.01f;
		}
		else if (_arcToastPanel.Visible)
		{
			_arcToastPanel.Visible = false;
		}

		if (_povOpeningRemainSec > 0f)
		{
			_povOpeningRemainSec = MathF.Max(0f, _povOpeningRemainSec - d);
			float alpha = _povOpeningRemainSec < 0.75f ? Mathf.Clamp(_povOpeningRemainSec / 0.75f, 0f, 1f) : 1f;
			_povOpeningPanel.Modulate = new Color(1f, 1f, 1f, alpha);
			_povOpeningPanel.Visible = _povOpeningRemainSec > 0.01f;
		}
		else if (_povOpeningPanel.Visible)
		{
			_povOpeningPanel.Visible = false;
		}

		if (_povDualSubRemainSec > 0f)
		{
			_povDualSubRemainSec = MathF.Max(0f, _povDualSubRemainSec - d);
			if (_povSpeechSubRemainSec > 0f)
			{
				_povSpeechSubRemainSec = MathF.Max(0f, _povSpeechSubRemainSec - d);
				float spAlpha = _povSpeechSubRemainSec < 0.75f ? Mathf.Clamp(_povSpeechSubRemainSec / 0.75f, 0f, 1f) : 1f;
				_lblPovDualSpeech.Modulate = new Color(1f, 1f, 1f, spAlpha);
				_lblPovDualSpeech.Visible = _povSpeechSubRemainSec > 0.01f;
			}
			else if (_lblPovDualSpeech.Visible)
			{
				_lblPovDualSpeech.Visible = false;
			}
			if (_povDualSubRemainSec <= 0.01f)
			{
				_povShowingLlmSubtitle = false;
				_lblPovDualMono.Visible = false;
			}
		}

		if (_povExchangeRemainSec > 0f)
		{
			_povExchangeRemainSec = MathF.Max(0f, _povExchangeRemainSec - d);
			float exAlpha = _povExchangeRemainSec < 1.2f ? Mathf.Clamp(_povExchangeRemainSec / 1.2f, 0f, 1f) : 1f;
			_lblPovDualExchange.Modulate = new Color(1f, 1f, 1f, exAlpha);
			_lblPovDualExchange.Visible = _povExchangeRemainSec > 0.01f;
		}
		else if (_lblPovDualExchange.Visible)
		{
			_lblPovDualExchange.Visible = false;
		}

		// 开局 4.5s 主角定妆卡显示期间自动让位隐藏特写字幕，定妆结束自动恢复
		bool hasAnyLine = _povDualSubRemainSec > 0.01f || _povExchangeRemainSec > 0.01f
			|| (!_povShowingLlmSubtitle && !string.IsNullOrWhiteSpace(_povLastStatusLine));
		if (_povOpeningRemainSec > 0.01f)
		{
			_povDualSubAnchor.Visible = false;
		}
		else if (hasAnyLine)
		{
			float containerAlpha = _povShowingLlmSubtitle
				? (_povDualSubRemainSec > 0.01f ? (_povDualSubRemainSec < 1.2f ? Mathf.Clamp(_povDualSubRemainSec / 1.2f, 0f, 1f) : 1f) : 1f)
				: (_povExchangeRemainSec > 0.01f ? 0.96f : 0.78f);
			_povDualSubAnchor.Modulate = new Color(1f, 1f, 1f, containerAlpha);
			_povDualSubAnchor.Visible = true;
		}
		else if (_povDualSubAnchor.Visible)
		{
			_povDualSubAnchor.Visible = false;
		}
	}

	public void PushNpcSpeechBubble(int npcId, string npcName, string occupation, bool isKol, string speechText, bool isPovCoStar = false)
	{
		_avatarStrip.PushSpeechBubble(npcId, npcName, occupation, isKol, speechText, isPovCoStar);
	}

	public void TickAvatars(Core.Simulation.SimulationEngine engine, IReadOnlyList<Core.Simulation.Agents.AppearanceGene>? genes, int selectedNpcId, bool revealSaboteurs, float dtSec)
	{
		_avatarStrip.Tick(engine, genes, selectedNpcId, revealSaboteurs, dtSec);
	}

	public void PushKillfeedEvent(BroadcastEvent evt)
	{
		Color accent = evt.Tier switch
		{
			BroadcastEventTier.S_Cataclysm => new Color(1.0f, 0.28f, 0.28f),
			BroadcastEventTier.A_Drama     => new Color(1.0f, 0.56f, 0.24f),
			BroadcastEventTier.B_Milestone => new Color(1.0f, 0.82f, 0.30f),
			_                              => new Color(0.42f, 0.84f, 1.0f)
		};

		// 新消息推入槽位 0，原槽位 0 下移至槽位 1（最多展示 2 条保持画面干净）
		_killfeed[1].Text = _killfeed[0].Text;
		_killfeed[1].RemainingSec = _killfeed[0].RemainingSec;
		_killfeed[1].Accent = _killfeed[0].Accent;

		_killfeed[0].Text = evt.FormattedHeadline;
		_killfeed[0].RemainingSec = 4.5f;
		_killfeed[0].Accent = accent;
		SyncKillfeedVisuals();
	}

	public void SetNarration(string text)
	{
		if (string.IsNullOrWhiteSpace(text)) return;
		string[] parts = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		_activeNarration = parts[0];
		_activeNarrationEn = parts.Length > 1 ? parts[1] : string.Empty;
	}

	public void Tick(float dtSec, BroadcastHudSnapshot snapshot, DirectorShotCommand? shot, float shotProgress, string focusTitle, string focusMeta, SubtitleEntry? subtitle, float manualYieldRemainSec = 0f, Core.Simulation.Live.LivePkHudSnapshot? liveSnap = null, BroadcastStatusSnapshot? statusSnapshot = null)
	{
		float vpW = _root.GetViewportRect().Size.X;
		if (vpW > 100f) ApplyResponsiveLayout(vpW);

		// 1. 更新 8s 翻面定时器（无内奸局由 snapshot.ShowMysteryTab 自动锁定只展示互动页签）
		_flipTimerSec += dtSec;
		if (_flipTimerSec >= 8.0f)
		{
			_flipTimerSec = 0f;
			_flipPageIndex++;
		}

		// 2. 顶部极简胶囊战况顶条（BroadcastStatusStrip，高度 <= 40px，5 项高信号信息 + 1.5s 解谜脉冲 + 三段氛围色）
		_topStatusStrip.Visible = _statusStripEnabled;
		int solvedNow = statusSnapshot?.CrisisStepsResolved ?? snapshot.SolvedSteps;
		int totalStepsNow = statusSnapshot?.CrisisTotalSteps ?? snapshot.TotalSteps;
		if (_lastSolvedSteps >= 0 && solvedNow > _lastSolvedSteps)
			_cluePulseRemainSec = 1.5f;
		_lastSolvedSteps = solvedNow;
		if (_cluePulseRemainSec > 0f)
			_cluePulseRemainSec = MathF.Max(0f, _cluePulseRemainSec - MathF.Max(0f, dtSec));

		var mood = statusSnapshot?.MoodStage
			?? (snapshot.IsPostDisaster ? BroadcastMoodStage.Climax : BroadcastMoodStage.Calm);
		Color moodColor = mood switch
		{
			BroadcastMoodStage.Climax => new Color(0.94f, 0.32f, 0.32f, 0.96f),
			BroadcastMoodStage.Tension => new Color(0.96f, 0.65f, 0.14f, 0.94f),
			_ => new Color(0.27f, 0.78f, 0.91f, 0.90f)
		};

		if (statusSnapshot != null)
		{
			_lblDisaster.Text = $"第{statusSnapshot.Generation}代 · {statusSnapshot.DisasterTitle} [{statusSnapshot.ComplexityTier}]";
			_lblCountdown.Text = statusSnapshot.TimeStatusText;
			_lblAlive.Text = $"存活 {statusSnapshot.AliveCount}/{statusSnapshot.TotalPopulation}";
			_lblClueLabel.Text = $"解谜 {solvedNow}/{totalStepsNow}";
			_lblHelipad.Visible = statusSnapshot.IsEvacuationPhase;
			if (statusSnapshot.IsEvacuationPhase)
				_lblHelipad.Text = $"撤离 {statusSnapshot.HelipadEvacuatedCount}/{statusSnapshot.HelipadCapacity}";
		}
		else
		{
			_lblDisaster.Text = snapshot.DisasterTitle;
			_lblCountdown.Text = snapshot.CountdownLabel;
			_lblAlive.Text = $"存活 {snapshot.AliveCount}/{snapshot.TotalCount}";
			_lblClueLabel.Text = $"解谜 {solvedNow}/{totalStepsNow}";
			_lblHelipad.Visible = true;
			_lblHelipad.Text = $"机坪 {snapshot.HelipadBoarded}/{snapshot.HelipadCapacity} · {snapshot.HelipadTag}";
		}

		_lblCountdown.AddThemeColorOverride("font_color", mood == BroadcastMoodStage.Climax
			? new Color(1.0f, 0.42f, 0.36f)
			: (mood == BroadcastMoodStage.Tension ? new Color(1.0f, 0.78f, 0.30f) : new Color(0.70f, 0.92f, 1.0f)));

		if (_cluePulseRemainSec > 0f)
		{
			float p = _cluePulseRemainSec / 1.5f;
			_scorePanelStyle.BorderColor = moodColor.Lerp(new Color(0.32f, 1.0f, 0.72f, 1.0f), p);
			_lblClueLabel.AddThemeColorOverride("font_color", new Color(0.36f, 1.0f, 0.74f));
			float s = 1.0f + 0.04f * MathF.Sin(p * MathF.PI);
			_scorePanel.PivotOffset = _scorePanel.Size * 0.5f;
			_scorePanel.Scale = new Vector2(s, s);
		}
		else
		{
			_scorePanelStyle.BorderColor = moodColor * new Color(1f, 1f, 1f, 0.65f);
			_lblClueLabel.AddThemeColorOverride("font_color", new Color(0.56f, 0.88f, 1.0f));
			_scorePanel.Scale = Vector2.One;
		}

		int visibleTotal = Math.Clamp(totalStepsNow, 1, _cluePips.Length);
		for (int i = 0; i < _cluePips.Length; i++)
		{
			_cluePips[i].Visible = i < visibleTotal;
			if (i < visibleTotal)
			{
				var style = i < solvedNow
					? _cluePipOnStyle
					: (i == solvedNow && snapshot.ActiveStepProgressPct > 0 ? _cluePipActiveStyle : _cluePipOffStyle);
				_cluePips[i].AddThemeStyleboxOverride("panel", style);
			}
		}

		_pkTugBar.AddThemeStyleboxOverride("fill", mood switch
		{
			BroadcastMoodStage.Climax => _moodFillClimax,
			BroadcastMoodStage.Tension => _moodFillTension,
			_ => _moodFillCalm
		});
		if (liveSnap != null && (liveSnap.TugBlueVotes + liveSnap.TugRedVotes) > 0)
		{
			_pkTugBar.Value = Math.Clamp(liveSnap.TugBlueRatio * 100f, 5f, 95f);
		}
		else
		{
			float solveRatio = totalStepsNow > 0 ? (float)solvedNow / totalStepsNow : 0f;
			float aliveRatio = snapshot.TotalCount > 0 ? (float)snapshot.AliveCount / snapshot.TotalCount : 1f;
			_pkTugBar.Value = Math.Clamp(30f + solveRatio * 45f + aliveRatio * 20f, 10f, 92f);
		}

		// 3. 左中 Killfeed 4.5s 自动淡出
		for (int i = 0; i < _killfeed.Length; i++)
		{
			if (_killfeed[i].RemainingSec > 0f)
				_killfeed[i].RemainingSec = MathF.Max(0f, _killfeed[i].RemainingSec - dtSec);
		}
		SyncKillfeedVisuals();

		// 4. 右上固定高度导播特写卡（手动接管时清晰显示剩余秒数与“恢复导播”按钮，杜绝进度条满格僵死误会）
		bool isManual = manualYieldRemainSec > 0.1f;
		_btnResumeDirector.Visible = isManual;
		if (isManual)
		{
			_lblDirectorReason.Text = $"手动接管 · {MathF.Ceiling(manualYieldRemainSec):0}s 后恢复导播";
			_lblDirectorReason.AddThemeColorOverride("font_color", new Color(1.0f, 0.80f, 0.30f));
			_directorHoldBar.Value = Math.Clamp((manualYieldRemainSec / AutoDirector.ManualYieldDurationSec) * 100f, 0f, 100f);
		}
		else
		{
			_lblDirectorReason.Text = shot != null ? $"自动 · {shot.ReasonLabel}" : "自动导播巡游";
			_lblDirectorReason.AddThemeColorOverride("font_color", new Color(0.46f, 0.88f, 1.0f));
			_directorHoldBar.Value = Math.Clamp(shotProgress * 100f, 0f, 100f);
		}
		_lblDirectorName.Text = focusTitle;
		_lblDirectorMeta.Text = focusMeta;

		// 5. 底部高对比警报提示（无内容时完全隐藏深色底板）
		if (liveSnap != null && liveSnap.ActiveClash != Core.Simulation.Live.LiveClashKind.None && !string.IsNullOrWhiteSpace(liveSnap.ActiveClashBanner))
		{
			_lblNarration.Text = $"{CleanUnsupportedGlyphs(liveSnap.ActiveClashBanner)}（余 {MathF.Ceiling(liveSnap.ActiveClashRemainSec):0}s）";
			_lblNarration.Visible = true;
			_narrationPanel.Visible = true;
		}
		else
		{
			_lblNarration.Text = string.Empty;
			_lblNarration.Visible = false;
			_narrationPanel.Visible = _witnessSubtitleRemainSec > 0.01f;
		}
		if (_witnessSubtitleRemainSec <= 0.01f)
			_lblSubtitleMain.Visible = false;
		_lblSubtitleSubEn.Visible = false;

		// 6. 左下互动翻面小卡 + 常驻合规标识与实时秒级时钟（剥离部分 Windows 字体易异常显示的彩色 Emoji）
		string cardTitle = CleanUnsupportedGlyphs(snapshot.FlipCardPageTitle);
		string line1 = CleanUnsupportedGlyphs(snapshot.FlipCardLine1);
		string line2 = CleanUnsupportedGlyphs(snapshot.FlipCardLine2);
		if (liveSnap != null && snapshot.ShowMysteryTab && (FlipPageIndex % 2 == 0))
		{
			if (liveSnap.MysteryLocked)
				cardTitle = $"[已锁票] {liveSnap.MysteryLockReason}";
			var slots = snapshot.SuspectSlots;
			if (slots.Count > 0)
			{
				var l1 = new List<string>(3);
				var l2 = new List<string>(3);
				for (int i = 0; i < slots.Count; i++)
				{
					int votes = i < liveSnap.MysterySlotVotes.Count ? liveSnap.MysterySlotVotes[i] : 0;
					string item = votes > 0 ? $"#{slots[i].SlotNumber}{slots[i].DisplayName}({votes})" : $"#{slots[i].SlotNumber}{slots[i].DisplayName}";
					if (i < 3) l1.Add(item); else l2.Add(item);
				}
				line1 = string.Join(" · ", l1);
				line2 = string.Join(" · ", l2);
			}
		}
		else if (liveSnap != null && liveSnap.DestinyGuessActive)
		{
			int dTotal = liveSnap.DestinyAliveVotes + liveSnap.DestinyRelayVotes;
			int alivePct = dTotal > 0 ? (int)MathF.Round(liveSnap.DestinyAliveVotes * 100f / dTotal) : 50;
			int relayPct = 100 - alivePct;
			string lockTag = liveSnap.DestinyLocked ? " [已封盘]" : "";
			line1 = $"宿命竞猜 #活 {alivePct}% vs #传火 {relayPct}%{lockTag}";
			if (!string.IsNullOrWhiteSpace(liveSnap.DestinyWinnerLabel))
				line2 = liveSnap.DestinyWinnerLabel;
		}
		else if (liveSnap != null && (liveSnap.TugBlueVotes + liveSnap.TugRedVotes) > 0)
		{
			line1 = $"拔河 蓝{liveSnap.TugBlueVotes} : 红{liveSnap.TugRedVotes}（{MathF.Ceiling(liveSnap.TugRemainSec):0}s结算）";
		}
		else if (FlipPageIndex % 2 == 1)
		{
			// 精简高对比 2 行核心互动口令（适配 720p 直播秒读）
			line1 = "口令: #投票 / #预测 / #看 姓名";
			line2 = "切镜: 7机坪 · 8领袖 · 9焦点";
		}
		_lblFlipTitle.Text = cardTitle;
		_lblFlipLine1.Text = line1;
		_lblFlipLine2.Text = line2;
		_lblComplianceClock.Text = CleanUnsupportedGlyphs(snapshot.ComplianceBadgeText);

		// 7. 右侧紧凑投票统计小符号徽章
		if (liveSnap != null)
		{
			int camTotal = liveSnap.CamHelipadVotes + liveSnap.CamLeaderVotes + liveSnap.CamSuspectVotes;
			int suspectTotal = 0;
			for (int i = 0; i < liveSnap.MysterySlotVotes.Count; i++)
				suspectTotal += liveSnap.MysterySlotVotes[i];
			bool hasAnyStats = liveSnap.IsLiveActive || camTotal > 0 || suspectTotal > 0 || liveSnap.BlueSponsoredCount > 0 || liveSnap.RedSponsoredCount > 0 || liveSnap.MysteryLocked;
			_voteStatsPanel.Visible = hasAnyStats;
			if (hasAnyStats)
			{
				_lblVoteTug.Text = $"[战] 蓝{liveSnap.TugBlueVotes} : 红{liveSnap.TugRedVotes} ({MathF.Ceiling(liveSnap.TugRemainSec):0}s)";
				_lblVoteCam.Text = $"[镜] 坪{liveSnap.CamHelipadVotes}/3 · 领{liveSnap.CamLeaderVotes}/3 · 疑{liveSnap.CamSuspectVotes}/3";
				_lblVoteTitle.Text = $"[冠] 蓝{liveSnap.BlueSponsoredCount}/4 · 红{liveSnap.RedSponsoredCount}/4";
				if (snapshot.ShowMysteryTab)
				{
					var sb = new System.Text.StringBuilder("[查]");
					for (int i = 0; i < snapshot.SuspectSlots.Count && i < liveSnap.MysterySlotVotes.Count; i++)
					{
						if (i > 0) sb.Append(' ');
						sb.Append($"#{snapshot.SuspectSlots[i].SlotNumber}:{liveSnap.MysterySlotVotes[i]}");
					}
					if (liveSnap.MysteryLocked) sb.Append(" [锁]");
					_lblVoteSuspect.Text = sb.ToString();
					_lblVoteSuspect.Visible = true;
				}
				else
				{
					_lblVoteSuspect.Visible = false;
				}
			}
		}
		else
		{
			_voteStatsPanel.Visible = false;
		}
	}

	private static string CleanUnsupportedGlyphs(string text)
	{
		if (string.IsNullOrEmpty(text)) return string.Empty;
		return text
			.Replace("⚔️", "[互动]", StringComparison.Ordinal)
			.Replace("⚔", "[互动]", StringComparison.Ordinal)
			.Replace("🕵️", "[破案]", StringComparison.Ordinal)
			.Replace("🕵", "[破案]", StringComparison.Ordinal)
			.Replace("🤖", "[AI]", StringComparison.Ordinal)
			.Replace("●", "▪", StringComparison.Ordinal)
			.Trim();
	}

	private void SyncKillfeedVisuals()
	{
		for (int i = 0; i < _killfeed.Length; i++)
		{
			var slot = _killfeed[i];
			bool show = slot.RemainingSec > 0.01f && !string.IsNullOrWhiteSpace(slot.Text);
			slot.Panel.Visible = show;
			if (!show) continue;
			slot.Label.Text = slot.Text;
			// 短消息紧凑单行；长消息按分辨率宽度自动换行，避免截断或越界碰撞顶栏/右栏
			int wrapLen = _lastCompact720 ? 18 : 28;
			bool wrapLong = slot.Text.Length > wrapLen;
			slot.Label.AutowrapMode = wrapLong ? TextServer.AutowrapMode.WordSmart : TextServer.AutowrapMode.Off;
			slot.Label.CustomMinimumSize = wrapLong ? new Vector2(_lastCompact720 ? 290f : 440f, 0f) : Vector2.Zero;
			float alpha = slot.RemainingSec < 0.8f ? Mathf.Clamp(slot.RemainingSec / 0.8f, 0f, 1f) : 1f;
			slot.Panel.Modulate = new Color(1f, 1f, 1f, alpha);
			if (slot.Panel.GetThemeStylebox("panel") is StyleBoxFlat sb)
				sb.BorderColor = new Color(slot.Accent.R, slot.Accent.G, slot.Accent.B, 0.78f * alpha);
		}
	}

	private static Label MakeHudLabel(string text, int fontSize, Color color, int outlineSize = 2)
	{
		var lbl = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore };
		lbl.AddThemeFontSizeOverride("font_size", fontSize);
		lbl.AddThemeColorOverride("font_color", color);
		lbl.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.04f, 0.08f, 0.92f));
		lbl.AddThemeConstantOverride("outline_size", outlineSize);
		return lbl;
	}

	private static Label MakeOutlinedSubtitleLabel(int fontSize, Color color, int outlineSize)
	{
		var lbl = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center,
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		lbl.AddThemeFontSizeOverride("font_size", fontSize);
		lbl.AddThemeColorOverride("font_color", color);
		lbl.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.06f, 0.96f));
		lbl.AddThemeConstantOverride("outline_size", outlineSize);
		return lbl;
	}

	private static StyleBoxFlat MakeGlassStyle(Color bg, Color border, int radius, int padX, int padY) => new()
	{
		BgColor = bg,
		BorderColor = border,
		CornerRadiusTopLeft = radius, CornerRadiusTopRight = radius,
		CornerRadiusBottomLeft = radius, CornerRadiusBottomRight = radius,
		BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
		ContentMarginLeft = padX, ContentMarginRight = padX, ContentMarginTop = padY, ContentMarginBottom = padY
	};

	private static StyleBoxFlat MakeSolidBar(Color color, int radius) => new()
	{
		BgColor = color,
		CornerRadiusTopLeft = radius, CornerRadiusTopRight = radius,
		CornerRadiusBottomLeft = radius, CornerRadiusBottomRight = radius
	};
}
