using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Broadcast;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Core.Simulation.Live;
using Core.Simulation.Narrative;
using Core.Simulation.World;
using Engine.Presentation.Audio;
using Engine.Presentation.Camera;
using Engine.Presentation.Crowd;
using Engine.Presentation.Live;
using Engine.Presentation.UI;
using Engine.Presentation.World;
using Godot;

namespace Engine.Presentation;

/// <summary>
/// Godot 4 主沙盒编排器：
/// - 驱动纯 C# Core.Simulation 与 Core.LLMBridge（TriggerGate + 双轨异步大模型）
/// - 同步千人拟人渲染、贴地道路与车流、15 槽位屏幕空间喊话气泡对象池
/// - 构建内嵌控制 HUD 与 NPC 实时透视面板（展示 AI 内心独白与策略偏置）
/// </summary>
public partial class MainSandboxController : Node3D
{
	private GodCameraController _camera = null!;
	private WorldAndTrafficRenderer _worldRenderer = null!;
	private CrowdMultiMeshRenderer _crowdRenderer = null!;
	private KaijuRenderer _kaijuRenderer = null!;
	private SpeechBubblePool _bubblePool = null!;
	private ThoughtBubblePool _thoughtBubblePool = null!;

	private SimulationEngine _engine = null!;
	private LLMScheduler _llmScheduler = null!;
	private DisasterArchiveLibrary _archiveLibrary = null!;
	private CivilizationRelicBank _relicBank = null!;
	private SurvivorLineageStore _lineageStore = null!;
	private TorchLineageBank _torchBank = null!;
	private CivilizationRelic? _inspectedRelic;
	private AppearanceGene[] _genes = Array.Empty<AppearanceGene>();
	private string _activeDisasterTitle = "城市特大火灾";

	private bool _paused;
	private float _speedMultiplier = 1.0f;
	private int _selectedNpcId = 0;
	private bool _followSelectedNpc;
	private float _uiRefreshAccum;
	private float _simAccum;
	private bool _endgameShown;
	private bool _chatFeedExpanded = true;
	private int _streamingNpcId = -1;
	private string _streamingMonologue = string.Empty;
	private string _streamingSpeech = string.Empty;

	// 底部全城实时互动聊天气泡流（含图片表情贴纸 + 顶部单人流式呼吸思考栏，点击可定位）
	private PanelContainer _chatFeedPanel = null!;
	private ScrollContainer _chatFeedScroll = null!;
	private Label _lblStreamThinkingBar = null!;
	private VBoxContainer _chatFeedList = null!;
	private Button _btnToggleChatFeed = null!;

	// 左右可折叠抽屉与自适应高度引用（保证绝不与中部广场/快讯重叠，且左侧不拖空黑长条）
	private PanelContainer _leftDrawerPanel = null!;
	private ScrollContainer _leftDrawerScroll = null!;
	private VBoxContainer _leftDrawerContent = null!;
	private PanelContainer _rightDrawerPanel = null!;
	private Button _btnToggleLeftDrawer = null!;
	private Button _btnToggleRightDrawer = null!;

	// 已取消无意义的视口局部截屏，将本地显存与算力 100% 留给纯文本高速流式 AI 思考
	// 顶部突发黑天鹅与外交权谋快讯队列
	private readonly Queue<NewsAlertEvent> _newsQueue = new();
	private NewsAlertEvent? _activeNews;
	private float _newsTimerSec;

	// 两侧抽屉与 P2 16:9 观演 HUD 双模切换（默认进入纯净观演模式，按 F2 无缝双向切换完整科研 UI）
	private Control _researchHudRoot = null!;
	private BroadcastHudController _broadcastHud = null!;
	private IntermissionRecapOverlay _intermissionRecap = null!;
	private readonly BroadcastEventBus _broadcastBus = new();
	private readonly AutoDirector _autoDirector = new();
	private readonly SubtitleQueue _subtitleQueue = new();
	private List<BroadcastSuspectSlot> _broadcastSuspectSlots = new();
	private bool _isBroadcastMode = true;
	private float _broadcastClockSec;
	private long _lastWallClockTicks;
	private float _postDisasterWallClockDebtSec;
	private float _commentaryTimerSec = 2.0f;
	private bool _commentaryInFlight;
	private int _lastFocalSpeakerId = -1;
	private float _directorDesiredYaw = 0.42f;
	private float _directorDesiredPitch = MiniatureBattlefieldConfig.CameraPitchOverview;
	private Vector3 _smoothedLeadOffset;
	private float _occlusionRecheckAccum;
	private float _celebrationOutroRemainSec;
	private bool _victoryFinalized;
	private bool _finaleSfxPlayed;
	private bool _autoNextRoundEnabled = true;
	private bool _autoNextOutroActive;
	private float _autoNextRemainSec;
	private float _intermissionRecapSec = ResolveIntermissionRecapSecFromEnv();
	private const float AutoNextVictoryDurationSec = 35.0f; // 满破拦截后默认 35s 快速庆功复盘收尾
	private const float AutoNextDefeatDurationSec = 10.0f;
	private const float PreloadHardTimeoutSec = 55.0f;
	private readonly BroadcastContentGuard _contentGuard = new();
	private readonly LLMCostGovernor _costGovernor = new();
	private readonly LiveHealthMonitor _healthMonitor = new();
	private readonly NarrativeDirector _narrativeDirector = new();
	private int _lastHealthSucceededCount;
	private int _lastHealthFailedCount;
	private float _checkpointSaveAccumSec;
	private Core.Simulation.World.EvacAircraftState _lastHelipadState = Core.Simulation.World.EvacAircraftState.StandbyRefueling;
	private BroadcastAudioManager? _audioManager;
	private VBoxContainer? _advancedExperimentBox;

	// 内嵌 HUD 控件引用（顶部通栏分组徽章 + 智能空态 KOL 榜 + 右侧卡片化分层透视）
	private Label _lblTopDisaster = null!;
	private Label _lblTopTimer = null!;
	private Label _lblTopMetrics = null!;
	private Label _lblLlmStats = null!;
	private Label _lblKolHeader = null!;
	private Label _lblKolEmptyHint = null!;
	private ScrollContainer _kolScroll = null!;
	private const int MaxKolRankSlots = 32;
	private readonly Button[] _kolRankButtons = new Button[MaxKolRankSlots];
	private readonly int[] _kolRankNpcIds = new int[MaxKolRankSlots];
	private Label _lblNpcHeader = null!;
	private Label _lblNpcSubHeader = null!;
	private ProgressBar _barNpcHp = null!;
	private ProgressBar _barNpcFood = null!;
	private ProgressBar _barNpcPanic = null!;
	private Label _lblNpcHpVal = null!;
	private Label _lblNpcFoodVal = null!;
	private Label _lblNpcPanicVal = null!;
	private RichTextLabel _rtNpcDetail = null!;
	private OptionButton _optDisaster = null!;
	private OptionButton _optIntensity = null!;
	private OptionButton _optScale = null!;
	private int? _customEnvPopulation;
	private string _envDisasterTypeKey = string.Empty;
	private bool _envDisasterTypeUsed;
	private OptionButton _optMaxKols = null!;
	private OptionButton _optSaboteurMode = null!;
	private OptionButton _optPovArchetype = null!;
	private CheckBox _chkObserverRevealSaboteur = null!;
	private VBoxContainer _saboteurRevealBox = null!;
	private Label _lblSaboteurRevealHint = null!;
	private const int MaxSaboteurUiSlots = 4;
	private readonly Button[] _saboteurRevealButtons = new Button[MaxSaboteurUiSlots];
	private readonly int[] _saboteurRevealNpcIds = new int[MaxSaboteurUiSlots];
	private CheckBox _chkIdlePerformance = null!;
	private bool _cloudCpuLiteMode;
	private OptionButton _optLlmTrack = null!;
	private OptionButton _optLlmRateLimit = null!;
	private List<LlmPresetOption> _llmPresetOptions = new();
	private bool _userSetRateLimitManually;

	// 开局三阶段预热 Loading 遮罩层（自适应 A 方案：冻结模拟时钟，等待灾难 + 3步线索 + 首批核心 AI 灵魂觉醒后再正式开始）
	private bool _isPreloading;
	private int _preloadTargetAwakened;
	private float _preloadElapsedSec;
	private readonly List<string> _preloadRecentAwakenings = new(4);
	private string _dataDir = string.Empty;
	private string _saveDir = string.Empty;
	private string _telemetryDir = string.Empty;
	private RunTelemetryLogger? _telemetryLogger;
	private readonly LivePkEngine _livePkEngine = new();
	private LiveInteractionGateway? _liveGateway;
	private readonly NextRoundBallot _nextRoundBallot = new();
	private readonly RoundPredictionBook _predictionBook = new();
	private readonly L1EnvironmentEventEngine _l1EventEngine = new();
	private LocalLiveEventGateway? _localLiveEventGateway;
	private string? _adminNextDisasterCategory;
	private float _liveStatePushAccum;
	private ColorRect _loadingBackdrop = null!;
	private Label _lblLoadingTitle = null!;
	private Label _lblLoadingEngine = null!;
	private Label _lblLoadingSteps = null!;
	private ProgressBar _barLoadingProgress = null!;
	private Label _lblLoadingPercent = null!;
	private Label _lblLoadingLive = null!;
	private Button _btnSkipLoading = null!;
	private Button _btnLoadingSwitchMock = null!;
	private float _uiScaleFactor = 1.0f;
	private Button _btnPause = null!;
	private Button _btnSpeed = null!;
	private Button _btnUiScale = null!;
	private Button _btnOpenLibrary = null!;
	private ColorRect _exitConfirmBackdrop = null!;
	private Button _btnExitToggleFullscreen = null!;
	private Button _btnExitCancel = null!;
	private Button _btnOpenEvolution = null!;
	private Button _btnOpenCrisis = null!;
	private Button _btnShowEndgame = null!;
	private Button _btnEndgameNextGen = null!;

	// 城市抗灾资料馆阅览大屏控件（纯观察只读，查阅跨局高存活案例与演化流程）
	private ColorRect _libraryBackdrop = null!;
	private Label _lblLibrarySubtitle = null!;
	private VBoxContainer _libraryCasesBox = null!;

	// 跨轮次幸存者代际传承与最优存活方式分析大屏控件
	private ColorRect _evolutionBackdrop = null!;
	private Label _lblEvolutionSummary = null!;
	private VBoxContainer _evolutionBodyBox = null!;

	// 隐藏灾前危机线索与破解进度观察窗（对观察者全程保密，仅展示已公开线索与 AI 摸索进度）
	private ColorRect _crisisBackdrop = null!;
	private Label _lblCrisisSubtitle = null!;
	private VBoxContainer _crisisBodyBox = null!;

	// 突发快讯横幅控件
	private PanelContainer _newsBannerPanel = null!;
	private StyleBoxFlat _newsBannerStyle = null!;
	private Label _lblNewsBanner = null!;
	private Button _btnNewsLocate = null!;

	// 终局总结大屏弹窗控件
	private ColorRect _endgameBackdrop = null!;
	private PanelContainer _endgamePanel = null!;
	private StyleBoxFlat _endgamePanelStyle = null!;
	private Label _lblEndgameTitle = null!;
	private Label _lblEndgameSubtitle = null!;
	private Label _lblEndgameStatsLeft = null!;
	private Label _lblEndgameFactionsRight = null!;
	private Label _lblEndgameListHeader = null!;
	private VBoxContainer _endgameListBox = null!;

	public override void _Ready()
	{
		ApplyStartupFullscreen();
		_camera = GetNode<GodCameraController>("GodCamera");
		_worldRenderer = GetNode<WorldAndTrafficRenderer>("WorldAndTraffic");
		_crowdRenderer = GetNode<CrowdMultiMeshRenderer>("CrowdRenderer");
		_camera.OnGroundClicked += HandleGroundClick;
		_camera.OnManualPanStarted += () =>
		{
			_followSelectedNpc = false;
			_autoDirector.NotifyManualPanStarted();
		};

		_cloudCpuLiteMode = DetectCloudCpuLiteArg();
		if (_cloudCpuLiteMode)
		{
			ApplyCloudCpuLiteRenderSettings();
			_crowdRenderer.ApplyCloudCpuLiteMode();
			GD.Print("[MainSandboxController] 已启用 --cloud-cpu-lite 纯 CPU 轻量渲染模式（关闭 MSAA/阴影/Glow/SSAO，保留地貌配色与 26° 构图）");
		}
		else
		{
			EnableAtmosphericGlow();
		}
		_worldRenderer.BindSceneAtmosphere(
			GetNodeOrNull<WorldEnvironment>("WorldEnvironment"),
			GetNodeOrNull<DirectionalLight3D>("SunLight"),
			_camera,
			_cloudCpuLiteMode);

		// 跨局持久化「城市抗灾资料馆」与「幸存者代际传承仓库」：
		// 注意 Godot 4 导出发行版应使用 !OS.HasFeature("editor")（OS.HasFeature("standalone") 在 4.8 PCK 导出下可能返回 false 导致退回 res://..！）；
		// - Windows/Linux 独立发布版存放在 exe 同级目录（容器内即 /app）；
		// - macOS 独立 .app 受 App Translocation 只读沙盒保护，存入标准可写 UserDataDir；
		// - 编辑器态存放在项目根目录旁。
		string dataDir = !OS.HasFeature("editor")
			? (OS.HasFeature("macos") ? OS.GetUserDataDir() : OS.GetExecutablePath().GetBaseDir())
			: ProjectSettings.GlobalizePath("res://..");
		_dataDir = dataDir;
		GD.Print($"[MainSandboxController] 数据目录 _dataDir = {_dataDir} (isEditor={OS.HasFeature("editor")})");
		_kaijuRenderer = new KaijuRenderer { Name = "KaijuRenderer" };
		AddChild(_kaijuRenderer);
		_kaijuRenderer.Initialize(_dataDir, _cloudCpuLiteMode);
		_archiveLibrary = DisasterArchiveLibrary.LoadOrCreate(System.IO.Path.Combine(ResolveSaveDir(dataDir), "DisasterArchiveLibrary.json"));
		_relicBank = CivilizationRelicBank.LoadOrCreate(System.IO.Path.Combine(ResolveSaveDir(dataDir), "CivilizationRelicBank.json"));
		_lineageStore = SurvivorLineageStore.LoadOrCreate(System.IO.Path.Combine(ResolveSaveDir(dataDir), "SurvivorLineage.json"));
		_saveDir = ResolveSaveDir(dataDir);
		_telemetryDir = ResolveTelemetryDir(dataDir);
		string torchSaveDir = System.Environment.GetEnvironmentVariable("TORCH_SAVE_DIR")?.Trim() ?? string.Empty;
		if (string.IsNullOrWhiteSpace(torchSaveDir))
			torchSaveDir = _saveDir;
		_torchBank = TorchLineageBank.LoadOrCreate(System.IO.Path.Combine(torchSaveDir, "TorchLineageBank.json"));
		_livePkEngine.LoadDetectiveLeaderboard(System.IO.Path.Combine(_saveDir, "DetectiveLeaderboard.json"));

		// 可配置本地并发推理（读取环境变量 LLM_MAX_PARALLEL，范围 1~4；本地 8GB 显存 Strata/Ollama 默认 1 并发 + 静态前缀缓存吞吐最优且零排队延迟）
		int maxParallel = 1;
		string? envParallel = System.Environment.GetEnvironmentVariable("LLM_MAX_PARALLEL");
		if (!string.IsNullOrWhiteSpace(envParallel) && int.TryParse(envParallel.Trim(), out int parsedPar))
			maxParallel = Mathf.Clamp(parsedPar, 1, 4);

		double initIntervalSec = 0.0;
		string? envInterval = System.Environment.GetEnvironmentVariable("LLM_MIN_INTERVAL_SEC");
		string? envLiveInterval = System.Environment.GetEnvironmentVariable("LLM_LIVE_THOUGHT_INTERVAL_SEC");
		if (!string.IsNullOrWhiteSpace(envInterval) && double.TryParse(envInterval.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedIntv))
			initIntervalSec = Math.Clamp(parsedIntv, 0.0, 60.0);
		else if (!string.IsNullOrWhiteSpace(envLiveInterval) && double.TryParse(envLiveInterval.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedLiveIntv))
			initIntervalSec = Math.Clamp(parsedLiveIntv, 0.0, 60.0);

		double resolvedLiveIntervalSec = LlmRuntimeOptionResolver.ResolveLiveThoughtIntervalSeconds(
			isLiveMode: true,
			isCloudMode: true,
			envOverride: envLiveInterval ?? envInterval);

		_llmScheduler = new LLMScheduler(gateOptions: new TriggerGateOptions
		{
			MinBatchSize = 1,
			MaxBatchSize = 1, // 严格 1 人 1 次真 SSE 流式调用：彻底告别批量调用与批量涌现，单人丝滑逐字输出！
			MaxBatchWaitSeconds = 0.2,
			MaxInFlightRequests = maxParallel,
			MaxRequestsPerSecond = Math.Max(3, maxParallel * 2),
			MinIntervalBetweenRequestsSeconds = initIntervalSec,
			CooldownP0Seconds = 3.0,
			CooldownP1Seconds = _isBroadcastMode ? 5.0 : 10.0,
			CooldownP2Seconds = _isBroadcastMode ? 7.0 : 14.0
		})
		{
			EnableVision = false,
			UseStreamingSingleMode = true,
			AutoGenerateCrisisPlan = true,
			RequirePeerConsensusForKol = true,
			LiveThoughtIntervalSec = resolvedLiveIntervalSec,
			CostGovernor = _costGovernor,
			BaseMinRequestIntervalSec = initIntervalSec
		};
		_llmScheduler.OnSpeechGenerated += HandleNpcSpeech;
		_llmScheduler.OnStreamThinkingUpdated += HandleStreamThinkingUpdate;
		_llmScheduler.OnDynamicDisasterInstalled += HandleDynamicDisasterInstalled;

		BuildOverlayHud();

		// P3 启动本地 HTTP 互动网关（127.0.0.1:18765，支持 /panel 直接打开 LiveTestPanel.html）
		string rulesPath = System.IO.Path.Combine(_dataDir, "live_pk_rules.json");
		_livePkEngine.ReloadRules(rulesPath);
		// L1 付费有界环境事件默认关闭（冷启动仅开 L0 观赏与投票），需显式设 ENABLE_L1_PAID_EVENTS=1 才开阀
		string? l1Raw = System.Environment.GetEnvironmentVariable("ENABLE_L1_PAID_EVENTS");
		_livePkEngine.EnableL1EnvironmentalEvents = !string.IsNullOrWhiteSpace(l1Raw) && l1Raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
		string? dailyBudgetRaw = System.Environment.GetEnvironmentVariable("DAILY_LLM_BUDGET_USD");
		if (double.TryParse(dailyBudgetRaw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedBudget) && parsedBudget > 0)
			_costGovernor.DailyBudgetUsd = parsedBudget;
		_audioManager = new BroadcastAudioManager { Name = "BroadcastAudioManager" };
		AddChild(_audioManager);
		_audioManager.Initialize(_dataDir);
		string panelPath = System.IO.Path.Combine(_dataDir, "LiveTestPanel.html");
		_liveGateway = new LiveInteractionGateway(panelPath);
		_liveGateway.Start();
		// v1.5.0-p3 本地轻量互动网关（默认关闭 LIVE_GATEWAY_ENABLED=0，开启时绑定 127.0.0.1:18766，绝不与 18765 冲突）
		_l1EventEngine.Enabled = _livePkEngine.EnableL1EnvironmentalEvents;
		_localLiveEventGateway = LocalLiveEventGateway.CreateFromEnvironment(BuildLocalLiveGatewayHealthJson);
		_localLiveEventGateway?.Start();
		_autoNextRoundEnabled = ResolveAutoNextRoundFromEnv();

		StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster?.Selected ?? 0);
	}

	private AmbientSceneKind ResolveCurrentAmbientScene()
	{
		if (_isPreloading || _engine == null) return AmbientSceneKind.City;

		var shotKind = _autoDirector.CurrentShot?.Kind;
		if (shotKind is DirectorShotKind.HelipadFocus or DirectorShotKind.HeliTakeoff)
			return AmbientSceneKind.Mountain;

		// 优先取当前聚焦人物的真实坐标与室内/地堡状态，否则取当前镜头焦点坐标
		float fx = _camera.FocusTarget.X;
		float fz = _camera.FocusTarget.Z;
		NPCAgent? focusedNpc = (_selectedNpcId >= 0 && _selectedNpcId < _engine.Agents.Count)
			? _engine.Agents[_selectedNpcId]
			: null;
		if (focusedNpc != null && focusedNpc.IsAlive && !focusedNpc.HasEscapedRegion)
		{
			fx = focusedNpc.X;
			fz = focusedNpc.Z;
			if (focusedNpc.ShelteredInId.HasValue)
				return AmbientSceneKind.Indoor;
		}

		// 灾爆且非满破大捷，或焦点处险情明显偏高时切入灾变环境底噪
		if ((_engine.RemainingCountdownHours <= 0f && _engine.EndState != SimulationEndState.DisasterAvertedVictory)
			|| _engine.Grid.SampleHazardAt(fx, fz) > 0.25f)
			return AmbientSceneKind.Disaster;

		// 室内地标近距（超市/医院/资料馆 <= 22m）切入柔和室内白噪音
		static float D2(float ax, float az, (float X, float Z) pt)
			=> (ax - pt.X) * (ax - pt.X) + (az - pt.Z) * (az - pt.Z);
		if (D2(fx, fz, _engine.Layout.LibraryPoint) <= 22f * 22f
			|| D2(fx, fz, _engine.Layout.HospitalPoint) <= 22f * 22f
			|| D2(fx, fz, _engine.Layout.SupermarketPoint) <= 22f * 22f)
			return AmbientSceneKind.Indoor;

		// 北山高地 / 旷野 -> 山野风声；东南树脂海湾沿岸 -> 轻柔海浪
		if (fz <= _engine.Layout.WildernessStartZ + 12f)
			return AmbientSceneKind.Mountain;
		if (fx >= 45f && fz >= 55f)
			return AmbientSceneKind.Coast;

		return AmbientSceneKind.City;
	}

	private static string ResolveWritableDir(string envKey, string dockerDir, string fallbackPath)
	{
		string? envDir = System.Environment.GetEnvironmentVariable(envKey)?.Trim();
		if (!string.IsNullOrWhiteSpace(envDir))
		{
			try { System.IO.Directory.CreateDirectory(envDir); } catch { }
			return envDir;
		}
		if (System.IO.Directory.Exists(dockerDir))
			return dockerDir;
		return fallbackPath;
	}

	private static string ResolveSaveDir(string dataDir) =>
		ResolveWritableDir("SAVE_DIR", "/data/saves", dataDir);

	private static string ResolveTelemetryDir(string dataDir) =>
		ResolveWritableDir("TELEMETRY_DIR", "/data/telemetry", System.IO.Path.Combine(dataDir, "test_logs"));

	/// <summary>
	/// 检测启动参数是否包含 --cloud-cpu-lite（2核4G 无 GPU Linux 云端极简渲染开关）
	/// </summary>
	private static bool DetectCloudCpuLiteArg()
	{
		foreach (string arg in OS.GetCmdlineArgs())
			if (string.Equals(arg.Trim(), "--cloud-cpu-lite", StringComparison.OrdinalIgnoreCase))
				return true;
		foreach (string arg in OS.GetCmdlineUserArgs())
			if (string.Equals(arg.Trim(), "--cloud-cpu-lite", StringComparison.OrdinalIgnoreCase))
				return true;
		string? envLite = System.Environment.GetEnvironmentVariable("CLOUD_CPU_LITE");
		return !string.IsNullOrWhiteSpace(envLite) && (envLite.Trim() == "1" || envLite.Trim().Equals("true", StringComparison.OrdinalIgnoreCase));
	}

	private void ApplyCloudCpuLiteRenderSettings()
	{
		var vp = GetViewport();
		if (vp != null)
		{
			vp.Msaa3D = Viewport.Msaa.Disabled;
			vp.ScreenSpaceAA = Viewport.ScreenSpaceAAEnum.Disabled;
		}
		var worldEnv = GetNodeOrNull<WorldEnvironment>("WorldEnvironment");
		if (worldEnv?.Environment != null)
		{
			worldEnv.Environment.GlowEnabled = false;
			worldEnv.Environment.SsaoEnabled = false;
		}
		var sunLight = GetNodeOrNull<DirectionalLight3D>("SunLight");
		if (sunLight != null)
			sunLight.ShadowEnabled = false;
	}

	/// <summary>
	/// 开启柔和 HDR 辉光（Glow/Bloom），让火焰炽芯、爆炸闪光、火星与外星轨道光柱呈现电影级光晕，普通建筑不发糊
	/// </summary>
	private void EnableAtmosphericGlow()
	{
		var worldEnv = GetNodeOrNull<WorldEnvironment>("WorldEnvironment");
		if (worldEnv?.Environment == null) return;
		var env = worldEnv.Environment;
		env.TonemapMode = Godot.Environment.ToneMapper.Aces;
		env.GlowEnabled = true;
		env.GlowIntensity = 0.72f;
		env.GlowStrength = 0.92f;
		env.GlowBloom = 0.22f;
		env.GlowHdrThreshold = MiniatureBattlefieldConfig.BloomHdrThreshold;
		env.GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Additive;
		env.SsaoEnabled = true;
		env.SsaoRadius = MiniatureBattlefieldConfig.SsaoRadius;
		env.SsaoIntensity = MiniatureBattlefieldConfig.SsaoIntensity;
	}

	public override void _ExitTree()
	{
		FinalizeTelemetryRun(manualAbort: _engine != null && !_engine.IsCompleted);
		_localLiveEventGateway?.Dispose();
		_liveGateway?.Dispose();
		_llmScheduler?.Dispose();
	}

	public override void _Input(InputEvent @event)
	{
		if (@event is InputEventKey key && key.Pressed && !key.Echo)
		{
			// F11 或 Alt+Enter：全屏 ↔ 窗口模式切换（默认启动即真全屏，无顶部标题栏与 Windows 任务栏）
			if (key.Keycode == Key.F11 || (key.Keycode == Key.Enter && key.AltPressed))
			{
				ToggleWindowFullscreen();
				GetViewport().SetInputAsHandled();
				return;
			}

			// F2：16:9 纯净观演模式 ↔ 完整科研 UI 无缝双向切换
			if (key.Keycode == Key.F2)
			{
				ToggleBroadcastMode();
				GetViewport().SetInputAsHandled();
				return;
			}

			// F4：POV 主角跟拍锁定 ↔ 自由自动导播 无缝切换
			if (key.Keycode == Key.F4)
			{
				bool following = _autoDirector.TogglePovFollowMode();
				_broadcastHud?.PushKillfeedEvent(new BroadcastEvent(
					BroadcastEventTier.B_Milestone,
					60,
					"pov_follow_toggle",
					following ? "已开启 POV 主角锁定跟拍 (F4 切换)" : "已切换为自由自动导播 (F4 切换)",
					_engine?.Torch.CurrentBearerNpcId ?? -1,
					0f, 0f, false, _broadcastClockSec));
				GetViewport().SetInputAsHandled();
				return;
			}

			// 退出确认/危机/演化/资料馆/终局弹窗打开时支持按 ESC 一键关闭（最上层退出确认优先响应）
			if (key.Keycode == Key.Escape)
			{
				if (_exitConfirmBackdrop != null && _exitConfirmBackdrop.Visible)
				{
					_exitConfirmBackdrop.Visible = false;
					GetViewport().SetInputAsHandled();
					return;
				}
				if (_crisisBackdrop != null && _crisisBackdrop.Visible)
				{
					_crisisBackdrop.Visible = false;
					GetViewport().SetInputAsHandled();
					return;
				}
				if (_evolutionBackdrop != null && _evolutionBackdrop.Visible)
				{
					_evolutionBackdrop.Visible = false;
					GetViewport().SetInputAsHandled();
					return;
				}
				if (_libraryBackdrop != null && _libraryBackdrop.Visible)
				{
					_libraryBackdrop.Visible = false;
					GetViewport().SetInputAsHandled();
					return;
				}
				if (_endgameBackdrop != null && _endgameBackdrop.Visible)
				{
					_endgameBackdrop.Visible = false;
					GetViewport().SetInputAsHandled();
				}
			}
		}
	}

	private static void ApplyStartupFullscreen()
	{
		// 默认强制无边框真全屏（彻底覆盖顶部标题栏与底部 Windows 任务栏）；仅显式设 WINDOW_FULLSCREEN=0 时保留窗口化调试
		string? raw = System.Environment.GetEnvironmentVariable("WINDOW_FULLSCREEN");
		if (!string.IsNullOrWhiteSpace(raw) && raw.Trim().ToLowerInvariant() is "0" or "false" or "no" or "off")
			return;

		try
		{
			DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, true);
			DisplayServer.WindowSetMode(DisplayServer.WindowMode.Fullscreen);
			// 若处于多屏或系统缩放环境，确保窗口矩形完整贴满主屏幕像素
			int screen = DisplayServer.WindowGetCurrentScreen();
			var rect = DisplayServer.ScreenGetSize(screen);
			var pos = DisplayServer.ScreenGetPosition(screen);
			if (rect.X > 0 && rect.Y > 0 && DisplayServer.WindowGetMode() == DisplayServer.WindowMode.Windowed)
			{
				DisplayServer.WindowSetPosition(pos);
				DisplayServer.WindowSetSize(rect);
			}
		}
		catch (Exception ex)
		{
			GD.PushWarning($"[MainSandboxController] 设置全屏模式失败：{ex.Message}");
		}
	}

	private static bool IsWindowFullscreen()
	{
		try
		{
			return DisplayServer.WindowGetMode() is DisplayServer.WindowMode.Fullscreen or DisplayServer.WindowMode.ExclusiveFullscreen;
		}
		catch
		{
			return false;
		}
	}

	private void ToggleWindowFullscreen()
	{
		try
		{
			if (IsWindowFullscreen())
			{
				DisplayServer.WindowSetMode(DisplayServer.WindowMode.Windowed);
				DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, false);
				int screen = DisplayServer.WindowGetCurrentScreen();
				var screenPos = DisplayServer.ScreenGetPosition(screen);
				var screenSize = DisplayServer.ScreenGetSize(screen);
				var winSize = screenSize.X > 0 && screenSize.Y > 0
					? new Vector2I(
						Math.Clamp(1440, 960, Math.Max(960, screenSize.X - 80)),
						Math.Clamp(810, 540, Math.Max(540, screenSize.Y - 100)))
					: new Vector2I(1440, 810);
				DisplayServer.WindowSetSize(winSize);
				if (screenSize.X > winSize.X && screenSize.Y > winSize.Y)
					DisplayServer.WindowSetPosition(screenPos + (screenSize - winSize) / 2);
			}
			else
			{
				DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, true);
				DisplayServer.WindowSetMode(DisplayServer.WindowMode.Fullscreen);
			}
		}
		catch (Exception ex)
		{
			GD.PushWarning($"[MainSandboxController] 切换全屏模式失败：{ex.Message}");
		}

		UpdateExitFullscreenButtonText();
	}

	private void UpdateExitFullscreenButtonText()
	{
		if (_btnExitToggleFullscreen == null) return;
		_btnExitToggleFullscreen.Text = IsWindowFullscreen() ? "退出全屏" : "进入全屏";
	}

	private void OpenExitConfirmDialog()
	{
		if (_exitConfirmBackdrop == null) return;
		UpdateExitFullscreenButtonText();
		_exitConfirmBackdrop.Visible = true;
		// 默认聚焦取消按钮，防止误触回车直接退出游戏
		_btnExitCancel?.GrabFocus();
	}

	private void ToggleBroadcastMode()
	{
		_isBroadcastMode = !_isBroadcastMode;
		if (_isBroadcastMode && _exitConfirmBackdrop != null)
			_exitConfirmBackdrop.Visible = false;
		ApplyBroadcastModeVisibility();
		RefreshHudText();
	}

	private void ApplyBroadcastModeVisibility()
	{
		if (_researchHudRoot != null)
			_researchHudRoot.Visible = !_isBroadcastMode;
		if (_broadcastHud != null)
			_broadcastHud.Visible = _isBroadcastMode && !_isPreloading;
		if (_bubblePool != null)
			_bubblePool.Visible = !_isBroadcastMode;
		if (_thoughtBubblePool != null)
			_thoughtBubblePool.Visible = _isBroadcastMode && !_isPreloading;
	}

	public override void _Process(double delta)
	{
		long nowWallTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		float wallDt = _lastWallClockTicks > 0
			? Math.Clamp((float)((nowWallTicks - _lastWallClockTicks) / (double)System.Diagnostics.Stopwatch.Frequency), 0f, 1.5f)
			: Mathf.Min((float)delta, 0.05f);
		_lastWallClockTicks = nowWallTicks;
		float dt = Mathf.Min((float)delta, 0.05f);

		// 开局三阶段预热阶段：冻结模拟时钟（T-28.0h 不扣倒计时、不耗口粮），只全速推进 LLM 生成灾难、3步线索与首批核心 AI 觉醒！
		if (_isPreloading)
		{
			_preloadElapsedSec += dt;
			if (!_engine.IsCompleted)
				_llmScheduler.Tick(_engine, _activeDisasterTitle, dt);

			DrainWorldFeedToChatPlaza();
			UpdatePreloadOverlay(dt);

			_crowdRenderer.SyncFromSimulation(_engine.Agents, _genes, 0f, _engine.Layout, _engine.NavGrid);
			_worldRenderer.SyncDynamicWorld(_engine, _selectedNpcId, dt);
			_camera.StepShake(dt);
			_bubblePool.UpdateBubbles(_camera, _engine.Agents, _engine.Layout, dt);

			_uiRefreshAccum += dt;
			if (_uiRefreshAccum >= 0.25f)
			{
				_uiRefreshAccum = 0f;
				RefreshHudText();
			}
			return;
		}

		float renderAlpha = 1f;
		const float fixedStep = 1f / 20f;
		if (!_paused && !_engine.IsCompleted)
		{
			// 认知配额双轨时钟 + 3D 柔和移动不冻帧：
			// - 灾前启用 UseThoughtQuotaClock：倒计时/代谢/施工/预热严格跟随完成的 AI 主思考配额 Δh，线上与本地总思考次数严格相等；
			// - 等待本地慢模型期间绝不冻住 3D 画面，仅按近期平均耗时柔和调速移动（本地 0.35x~0.85x，线上 1.0x）；
			// - 灾爆后（T <= 0）自动切回真实物理时钟主导。
			bool realPureAi = _engine.Config.PureAiMode && _llmScheduler.Mode != LLMRunMode.DemoMock;
			_engine.UseThoughtQuotaClock = realPureAi;

			double observedLatencySec = _llmScheduler.Client.LastLatencyMs > 100.0
				? _llmScheduler.Client.LastLatencyMs / 1000.0
				: 0.0;
			float visualMoveScale = realPureAi && _engine.RemainingCountdownHours > 0f
				? LlmRuntimeOptionResolver.ComputePreDisasterVisualMoveScale(_llmScheduler.Mode, observedLatencySec)
				: 1.0f;
			// 灾爆后（T <= 0）自动将倍速柔和钳制回 1x 并采用稳定物理时钟（1.0–1.5 模拟小时/现实分钟），
			// 绝不因灾前误开 12x 或高速云端 API 导致 13 秒狂飙 4.08h 闪电团灭！
			bool inPostDisaster = _engine.RemainingCountdownHours <= 0f;
			if (inPostDisaster && _speedMultiplier > 1.0f)
			{
				_speedMultiplier = 1.0f;
				if (_btnSpeed != null) _btnSpeed.Text = "1x";
			}

			float targetPostHoursPerSec = _engine.ComputeTargetPostDisasterHoursPerSec();
			float hoursPerSec;
			if (inPostDisaster)
			{
				hoursPerSec = targetPostHoursPerSec > 0f
					? targetPostHoursPerSec
					: LlmRuntimeOptionResolver.ComputePostDisasterSimHoursPerSec();
			}
			else if (realPureAi)
			{
				hoursPerSec = LlmRuntimeOptionResolver.ComputeAdaptiveSimHoursPerSec(
					_llmScheduler.Mode,
					observedLatencySec,
					_llmScheduler.Gate.MinRequestIntervalSeconds,
					_engine.Agents.Count,
					hasPendingAwakening: false);
			}
			else
			{
				hoursPerSec = SimulationEngine.DefaultSimHoursPerSec;
			}

			float effectiveSpeedMul = inPostDisaster ? MathF.Min(_speedMultiplier, 1.0f) : _speedMultiplier;
			_simAccum += dt * effectiveSpeedMul * visualMoveScale;
			int maxSubSteps = 24;
			float steppedPostSimSec = 0f;
			while (_simAccum >= fixedStep && maxSubSteps-- > 0 && !_engine.IsCompleted)
			{
				// 步进前记录上一物理帧位置快照，供渲染帧做满帧率（60/120/144Hz）线性插值，彻底消除 20Hz 车辆抖动！
				_worldRenderer.CapturePrevVisualSnapshot(_engine);
				_crowdRenderer.CapturePrevVisualSnapshot(_engine.Agents);
				bool wasPost = _engine.RemainingCountdownHours <= 0f;
				_engine.Step(fixedStep, simHoursPerSec: hoursPerSec);
				if (wasPost) steppedPostSimSec += fixedStep;
				_simAccum -= fixedStep;
			}
			// 云端低 FPS 有符号挂钟欠账补偿：仅在累计欠账 >= 0.10s 时冲销逻辑倒计时，杜绝 60/120 FPS 双计加速
			if (!inPostDisaster || targetPostHoursPerSec <= 0f || _engine.IsCompleted)
			{
				_postDisasterWallClockDebtSec = 0f;
			}
			else
			{
				_engine.AdvancePostDisasterByDebt(ref _postDisasterWallClockDebtSec, wallDt, steppedPostSimSec);
			}
			renderAlpha = Mathf.Clamp(_simAccum / fixedStep, 0f, 1f);
		}
		else
		{
			_postDisasterWallClockDebtSec = 0f;
		}

		// 消费灾难随机黑天鹅与 KOL 结盟/陷害快讯 + 底部广场实时死讯与争斗事件 + 线索突破/大捷庆典演出事件 + 怪兽广播事件 + 全灾种登场演出
		UpdateNewsBanner(dt);
		DrainWorldFeedToChatPlaza();
		DrainCelebrationEvents();
		DrainKaijuBroadcastEvents();
		ProcessDisasterOnsetCinematics(dt);
		_broadcastHud?.TickMilestoneOverlay(dt);
		_broadcastHud?.TickTorchRelayBanner(dt);

		// 检测到终局状态：
		// - 观演直播模式（且 AUTO_NEXT_ROUND=1，默认开启）：全结局（胜利/失败/全灭）一律走动态落幕演出，
		//   期间停止全部 LLM 调用（零额外 Token 浪费），倒计时结束自动无缝开启并加载下一场灾难！
		// - F2 科研模式（或 AUTO_NEXT_ROUND=0）：保留原有静态总结大屏方便人工复盘。
		if (_engine.IsCompleted && !_endgameShown)
		{
			bool isVictory = _engine.EndState == SimulationEndState.DisasterAvertedVictory;
			bool hasSurvivors = _engine.AliveCount > 0 && _engine.EndState != SimulationEndState.DisasterVictory;
			if (!_finaleSfxPlayed)
			{
				_finaleSfxPlayed = true;
				_audioManager?.PlayEventSfx(hasSurvivors ? "victory_cheer" : "defeat_sting");
			}
			if (_isBroadcastMode && _autoNextRoundEnabled)
			{
				if (!_autoNextOutroActive)
				{
					_autoNextOutroActive = true;
					_victoryFinalized = true;
					_btnShowEndgame.Visible = true;
					FinalizeTelemetryRun(manualAbort: false);
					RefreshHudText();

					if (_intermissionRecapSec <= 0f)
					{
						StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
						return;
					}

					_autoNextRemainSec = _intermissionRecapSec;
					if (_predictionBook.ParticipantCount > 0)
					{
						var predSettle = _predictionBook.Settle(_engine, _contentGuard);
						_broadcastBus.Publish(new BroadcastEvent(
							BroadcastEventTier.B_Milestone, 86, "l0_prediction", predSettle.SummaryText, -1, 0f, 0f, false, _broadcastClockSec));
					}
					var recap = RunRecapBuilder.Build(
						_engine,
						_broadcastBus,
						realDurationMinutes: _broadcastClockSec / 60f,
						guard: _contentGuard);
					_intermissionRecap?.ShowRecap(recap, _autoNextRemainSec);
				}

				_autoNextRemainSec -= dt;
				_intermissionRecap?.UpdateCountdown(_autoNextRemainSec);

				// 动态终局镜头：胜利聚焦广场欢庆烟花，失败慢拉全景缓缓环顾废墟与余烬
				var ctr = _engine.Layout.CenterSquarePoint;
				float gy = _engine.Layout.SampleTerrainHeight(ctr.X, ctr.Z);
				float finaleZoom = isVictory
					? MiniatureBattlefieldConfig.OverviewZoomMeters * 0.78f
					: MiniatureBattlefieldConfig.OverviewZoomMeters * 0.98f;
				float finaleYaw = _camera.Yaw + dt * (isVictory ? 0.08f : 0.055f);
				_camera.SmoothApproachCinematic(
					new Vector3(ctr.X, gy + 4f, ctr.Z),
					finaleZoom,
					MiniatureBattlefieldConfig.CameraPitchOverview,
					finaleYaw,
					dt,
					focusSmoothTime: 1.0f,
					zoomSmoothTime: 1.4f,
					angleSmoothTime: 0.9f);

				if (_autoNextRemainSec <= 0f)
				{
					// 全自动进入下一场灾难并自动触发预热开跑（24h 无人值守闭环）
					StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
					return;
				}
			}
			else if (isVictory)
			{
				if (!_victoryFinalized)
				{
					_victoryFinalized = true;
					_celebrationOutroRemainSec = 7.5f;
					_btnShowEndgame.Visible = true;
					FinalizeTelemetryRun(manualAbort: false);
					RefreshHudText();
				}
				_celebrationOutroRemainSec -= dt;
				var ctr = _engine.Layout.CenterSquarePoint;
				float gy = _engine.Layout.SampleTerrainHeight(ctr.X, ctr.Z);
				_camera.SmoothApproachCinematic(
					new Vector3(ctr.X, gy + 4f, ctr.Z),
					MiniatureBattlefieldConfig.OverviewZoomMeters * 0.78f,
					MiniatureBattlefieldConfig.CameraPitchOverview,
					_camera.Yaw,
					dt,
					focusSmoothTime: 0.9f,
					zoomSmoothTime: 1.2f,
					angleSmoothTime: 0.8f);
				if (_celebrationOutroRemainSec <= 0f)
				{
					_endgameShown = true;
					_paused = true;
					_btnPause.Text = "▶ 继续";
					RefreshHudText();
					OpenEndgameSummary();
				}
			}
			else
			{
				_endgameShown = true;
				_paused = true;
				_btnPause.Text = "▶ 继续";
				_btnShowEndgame.Visible = true;
				FinalizeTelemetryRun(manualAbort: false);
				RefreshHudText();
				OpenEndgameSummary();
			}
		}

		// 异步 LLM 单人真流式调度每帧非阻塞推进（纯文本高速流式，不截取玩家视口画面浪费显存）
		if (!_paused && !_engine.IsCompleted)
		{
			_llmScheduler.Tick(_engine, _activeDisasterTitle, dt);
		}

		// 严格同帧顺序：先按同一 renderAlpha 更新导播与跟随相机，再同步渲染人车/光环/名牌（零 1 帧相位差抖动！）
		UpdateBroadcastDirectorAndHud(dt, renderAlpha);
		if (!_isBroadcastMode || _autoDirector.IsYieldedToManual)
			UpdateCameraFollow(dt, renderAlpha);
		_camera.StepShake(dt);

		// 人物与怪兽姿态动画时钟上限钳制在 1.5x：高倍速（如 12x）仅加速物理位移与倒计时，避免原地鬼畜哆嗦
		float animDt = _paused ? 0f : dt * MathF.Min(_speedMultiplier, 1.5f);
		_crowdRenderer.SyncFromSimulation(_engine.Agents, _genes, animDt, _engine.Layout, _engine.NavGrid, renderAlpha);
		bool showReveal = (_chkObserverRevealSaboteur?.ButtonPressed == true) || _livePkEngine.IsSkyEyeActive;
		_worldRenderer.SyncDynamicWorld(_engine, _selectedNpcId, dt, revealSaboteurs: showReveal, renderAlpha: renderAlpha, showFocusNpcBadge: !_isBroadcastMode);
		_kaijuRenderer?.Sync(_engine, animDt);
		if (!_isBroadcastMode)
			_bubblePool.UpdateBubbles(_camera, _engine.Agents, _engine.Layout, dt);
		else if (_thoughtBubblePool != null)
			_thoughtBubblePool.UpdateThoughts(_camera, _engine, dt, _selectedNpcId);

		_uiRefreshAccum += dt;
		if (_uiRefreshAccum >= 0.2f)
		{
			_uiRefreshAccum = 0f;
			RefreshHudText();
		}
	}

	/// <summary>
	/// P2 广播级事件队列、26° 长焦自动导播、大字幕与 25s 零扣时解说调度
	/// </summary>
	private void UpdateBroadcastDirectorAndHud(float dt, float renderAlpha)
	{
		if (_engine == null || _broadcastHud == null) return;
		if (_isPreloading)
		{
			_broadcastHud.Visible = false;
			return;
		}
		_broadcastHud.Visible = _isBroadcastMode;

		_broadcastClockSec += dt;
		_subtitleQueue.Tick(dt);

		// 0. P3 安全消费 127.0.0.1:18765 本地 HTTP 互动网关入队指令 + 推进 60s 拔河/12s 神迹对冲
		ProcessLiveGatewayAndPkTick(dt);

		// 1. 按每秒最多 1 条从分级事件总线出队写入左中 Killfeed（S/A 级触发强制高光切镜）
		if (_broadcastBus.TryDequeueNext(_broadcastClockSec, out var nextEvt))
		{
			_broadcastHud.PushKillfeedEvent(nextEvt);
			if (nextEvt.ForceCameraCut && _isBroadcastMode)
				_autoDirector.TriggerPriorityEventShot(nextEvt);
		}

		// 2. 自动导播推进（仅纯净观演模式且未手动接管、未进入终局动态落幕演出时启用）
		if (_isBroadcastMode && !_paused && !_engine.IsCompleted && !_autoNextOutroActive)
		{
			bool switchedShot = _autoDirector.Tick(_engine, dt, _lastFocalSpeakerId, out var newShot) && newShot != null;
			if (_autoDirector.ConsumePovBoardedYieldNotice())
			{
				string safeYield = _contentGuard.SanitizeBroadcastText("主角已率先登机待飞，切回城内求生现场");
				_broadcastHud.ShowStoryAlertBanner("视角自动切换", safeYield, isPositive: true, durationSec: 3.5f);
				_broadcastBus.Publish(new BroadcastEvent(
					BroadcastEventTier.B_Milestone, 60, "pov_boarded_yield", safeYield, -1,
					_engine.Helipad.X, _engine.Helipad.Z, false, _broadcastClockSec));
			}
			if (switchedShot && newShot != null)
			{
				if (newShot.TargetNpcId >= 0 && newShot.TargetNpcId < _engine.Agents.Count)
					_selectedNpcId = newShot.TargetNpcId;

				float sx = newShot.TargetX;
				float sz = newShot.TargetZ;
				float sy;
				if (newShot.TargetNpcId >= 0 && newShot.TargetNpcId < _engine.Agents.Count)
				{
					var (ix, iz, fy, _) = _worldRenderer.SampleInterpolatedFocusTarget(_engine, newShot.TargetNpcId, renderAlpha);
					sx = ix; sz = iz; sy = fy;
				}
				else
				{
					sy = _engine.Layout.SampleTerrainHeight(sx, sz);
				}

				float checkZoom = newShot.EndZoomDistanceMeters > 1f ? newShot.EndZoomDistanceMeters : newShot.ZoomDistanceMeters;
				var (clearYaw, clearPitch, _) = AutoDirector.ComputeOptimalClearView(
					_engine.Layout, sx, sz, sy, _camera.Yaw, checkZoom, newShot.PitchRad);
				_directorDesiredYaw = clearYaw;
				_directorDesiredPitch = clearPitch;
				_occlusionRecheckAccum = 0f;
			}

			var curShot = _autoDirector.CurrentShot;
			if (curShot != null && !_autoDirector.IsYieldedToManual)
			{
				Vector3 targetPos;
				bool isTrackingMovingNpc = false;
				if (curShot.Kind == DirectorShotKind.TorchRelay && _autoDirector.TorchRelayElapsedSec < 1.2f)
				{
					// 前 1.2s 定格前任阵亡点，随后 2.3s 自动切回跟踪目标继承者
					var (dx, dz) = _autoDirector.TorchRelayDeathPoint;
					float dy = _engine.Layout.SampleTerrainHeight(dx, dz);
					_smoothedLeadOffset = _smoothedLeadOffset.Lerp(Vector3.Zero, 1f - Mathf.Exp(-4.0f * dt));
					targetPos = new Vector3(dx, dy + 0.9f, dz);
				}
				else if (curShot.TargetNpcId >= 0 && curShot.TargetNpcId < _engine.Agents.Count)
				{
					var npc = _engine.Agents[curShot.TargetNpcId];
					var (ix, iz, fy, inVeh) = _worldRenderer.SampleInterpolatedFocusTarget(_engine, curShot.TargetNpcId, renderAlpha);
					float ox = inVeh ? 0f : npc.VisualOffsetX;
					float oz = inVeh ? 0f : npc.VisualOffsetZ;

					// 电影感前导视线构图（Lead Room）：按移动速度微幅提前 0~3.2m，主角自然落在画面黄金后三分之一
					Vector3 desiredLead = Vector3.Zero;
					float speedSq = npc.VelX * npc.VelX + npc.VelZ * npc.VelZ;
					if (speedSq > 0.25f)
					{
						float speed = MathF.Sqrt(speedSq);
						float leadAmt = Math.Clamp(speed * 0.45f, 0.8f, MiniatureBattlefieldConfig.SoloPortraitLeadRoomMaxMeters);
						desiredLead = new Vector3((npc.VelX / speed) * leadAmt, 0f, (npc.VelZ / speed) * leadAmt);
					}
					_smoothedLeadOffset = _smoothedLeadOffset.Lerp(desiredLead, 1f - Mathf.Exp(-3.0f * dt));
					targetPos = new Vector3(ix + ox, fy + 1.0f, iz + oz) + _smoothedLeadOffset;
					isTrackingMovingNpc = true;
				}
				else if (curShot.Kind == DirectorShotKind.HeliTakeoff && _worldRenderer.ActiveHeliTakeoffWorldPos is Vector3 heliPos)
				{
					_smoothedLeadOffset = _smoothedLeadOffset.Lerp(Vector3.Zero, 1f - Mathf.Exp(-4.0f * dt));
					targetPos = heliPos + new Vector3(0f, 2.5f, 0f);
				}
				else
				{
					_smoothedLeadOffset = _smoothedLeadOffset.Lerp(Vector3.Zero, 1f - Mathf.Exp(-4.0f * dt));
					float gy = _engine.Layout.SampleTerrainHeight(curShot.TargetX, curShot.TargetZ);
					targetPos = new Vector3(curShot.TargetX, gy + 0.8f, curShot.TargetZ);
				}

				// 电影滑轨推轨（Ease-In-Out Dolly）+ 摇臂俯仰压低落位（零无意义持续旋转防止眼晕）
				float p = _autoDirector.ShotProgressRatio;
				float smoothP = p * p * (3f - 2f * p);
				float targetZoom = curShot.EndZoomDistanceMeters > 1f
					? Mathf.Lerp(curShot.ZoomDistanceMeters, curShot.EndZoomDistanceMeters, smoothP)
					: curShot.ZoomDistanceMeters;
				float basePitchNow = curShot.EndPitchRad > 0.05f
					? Mathf.Lerp(curShot.PitchRad, curShot.EndPitchRad, smoothP)
					: curShot.PitchRad;

				// 仅在目标确实被建筑/穹顶遮挡时才顺滑转向最近无遮挡角，视野清晰时绝不乱转
				_occlusionRecheckAccum += dt;
				if (_occlusionRecheckAccum >= 0.35f)
				{
					_occlusionRecheckAccum = 0f;
					float curOcc = AutoDirector.ComputeOcclusionScore(
						_engine.Layout, targetPos.X, targetPos.Z, targetPos.Y - 1.0f,
						_directorDesiredYaw, _directorDesiredPitch, targetZoom);
					if (curOcc > 1.0f)
					{
						var (cYaw, cPitch, _) = AutoDirector.ComputeOptimalClearView(
							_engine.Layout, targetPos.X, targetPos.Z, targetPos.Y - 1.0f,
							_directorDesiredYaw, targetZoom, basePitchNow);
						_directorDesiredYaw = cYaw;
						_directorDesiredPitch = cPitch;
					}
					else
					{
						float clearAtBase = AutoDirector.ComputeOcclusionScore(
							_engine.Layout, targetPos.X, targetPos.Z, targetPos.Y - 1.0f,
							_directorDesiredYaw, basePitchNow, targetZoom);
						if (clearAtBase <= 0.1f)
							_directorDesiredPitch = basePitchNow;
					}
				}

				// 二阶 SmoothDamp 电影阻尼运镜：切换飞抵柔顺大气，跟踪主角平稳贴合零抖动
				_camera.SmoothApproachCinematic(
					targetPos, targetZoom, _directorDesiredPitch, _directorDesiredYaw, dt,
					focusSmoothTime: isTrackingMovingNpc ? 0.42f : 0.72f,
					zoomSmoothTime: 0.95f,
					angleSmoothTime: 0.75f);
			}
		}

		// 3. 每 25s 发起零扣时 AI 赛事解说（Cloud 复用 CloudApiKeyRing；Local/Mock 静默降级为规则模板旁白）
		if (!_paused && !_engine.IsCompleted)
		{
			_commentaryTimerSec -= dt;
			if (_commentaryTimerSec <= 0f && !_commentaryInFlight)
			{
				_commentaryTimerSec = 25.0f;
				TriggerBroadcastCommentary();
			}
		}

		// 4. 组装 L0 观演快照并刷新黄金五区 HUD
		var snapshot = BroadcastStateBuilder.BuildSnapshot(
			_engine,
			_activeDisasterTitle,
			_broadcastSuspectSlots,
			_broadcastHud.FlipPageIndex,
			DateTimeOffset.Now);

		string focusTitle = "全城沙盘巡游";
		string focusMeta = "26° 长焦观演 · 实时演算";
		var curShotKind = _autoDirector.CurrentShot?.Kind;
		if (curShotKind == DirectorShotKind.HelipadFocus)
		{
			focusTitle = "城郊应急停机坪";
			focusMeta = $"登机 {_engine.Helipad.BoardedNpcIds.Count}/{_engine.Helipad.Capacity} · 油量 {_engine.Helipad.FuelPercent:F0}%";
		}
		else if (curShotKind == DirectorShotKind.HeliTakeoff)
		{
			focusTitle = "应急直升机 · 升空撤离";
			focusMeta = $"已载 {_engine.Helipad.DepartedNpcIds.Count} 人脱离受灾城市";
		}
		else if (curShotKind == DirectorShotKind.KaijuFocus)
		{
			var kFirst = _engine.ActiveKaijuModule?.Kaijus.FirstOrDefault(k => !k.HasCompletedRetreat);
			focusTitle = kFirst != null ? kFirst.Spec.DisplayName : "巨兽入侵";
			focusMeta = kFirst != null ? $"蓄力 {kFirst.ChargeProgress * 100f:F0}% · 威胁监控中" : "26° 巨兽专属镜头";
		}
		else if (curShotKind == DirectorShotKind.TorchRelay)
		{
			focusTitle = "🔥 薪火移交";
			focusMeta = _autoDirector.TorchRelayElapsedSec < 1.2f ? "定格前任阵亡处..." : "推进至新代火种继承者";
		}
		else if (curShotKind == DirectorShotKind.OnsetCinematic)
		{
			focusTitle = _activeDisasterTitle;
			focusMeta = "灾变全局态势";
		}
		else if (_selectedNpcId >= 0 && _selectedNpcId < _engine.Agents.Count && curShotKind != DirectorShotKind.OverviewBreath)
		{
			var sel = _engine.Agents[_selectedNpcId];
			focusTitle = sel.IsKol ? $"★ {sel.Name} · 领袖" : $"{sel.Name} · {sel.Occupation}";
			focusMeta = $"生命 {sel.Health * 100f:F0}% · 口粮 {sel.SuppliesDays:F1}天 · {(sel.IsAlive ? "存活" : "已遇难")}";
		}

		var liveHudSnap = _livePkEngine.BuildHudSnapshot() with
		{
			CamHelipadVotes = _autoDirector.GetVoteCount(ViewerCameraVoteTopic.Helipad),
			CamLeaderVotes = _autoDirector.GetVoteCount(ViewerCameraVoteTopic.Leader),
			CamSuspectVotes = _autoDirector.GetVoteCount(ViewerCameraVoteTopic.Suspect)
		};
		var statusSnapshot = _engine.GetBroadcastStatusSnapshot(_activeDisasterTitle);
		statusSnapshot = statusSnapshot with
		{
			DisasterTitle = _contentGuard.SanitizeBroadcastText(statusSnapshot.DisasterTitle),
			TimeStatusText = _contentGuard.SanitizeBroadcastText(statusSnapshot.TimeStatusText)
		};
		_broadcastHud.Tick(dt, snapshot, _autoDirector.CurrentShot, _autoDirector.ShotProgressRatio, focusTitle, focusMeta, _subtitleQueue.ActiveSubtitle, _autoDirector.ManualYieldRemainingSec, liveHudSnap, statusSnapshot);
		bool showSaboteurMaskNow = (_chkObserverRevealSaboteur?.ButtonPressed == true) || _livePkEngine.IsSkyEyeActive;
		_broadcastHud.TickAvatars(_engine, _genes, _selectedNpcId, showSaboteurMaskNow, dt);
		UpdateTorchHudCard();
	}

	private void UpdateTorchHudCard()
	{
		if (_broadcastHud == null || _engine == null || !_engine.Torch.IsActive)
		{
			_broadcastHud?.UpdateTorchProtagonistCard(false, 0, string.Empty, string.Empty, 0f, 0f, string.Empty, string.Empty);
			return;
		}
		int bearerId = _engine.Torch.CurrentBearerNpcId;
		if (bearerId < 0 || bearerId >= _engine.Agents.Count)
		{
			_broadcastHud.UpdateTorchProtagonistCard(false, 0, string.Empty, string.Empty, 0f, 0f, string.Empty, string.Empty);
			return;
		}
		var bearer = _engine.Agents[bearerId];
		var spec = ProtagonistArchetypeSpec.Get(bearer.PovArchetype);
		string archTag = spec != null ? spec.ShortTag : "火种";
		string intentChip = bearer.ActiveTaskKind switch
		{
			NpcTaskKind.Supply => "筹粮",
			NpcTaskKind.Medical => "救护",
			NpcTaskKind.Research => "排查",
			NpcTaskKind.Repair => ((bearer.X - _engine.Helipad.X) * (bearer.X - _engine.Helipad.X) + (bearer.Z - _engine.Helipad.Z) * (bearer.Z - _engine.Helipad.Z) <= 45f * 45f ? "修坪" : "抢修"),
			NpcTaskKind.Rescue => "施救",
			NpcTaskKind.Command => "统筹",
			_ => bearer.CurrentAction switch
			{
				ActionType.HoardSupplies => "筹粮",
				ActionType.Evacuate or ActionType.FleeDanger => "撤离",
				ActionType.FortifyShelter => "避难",
				_ => ""
			}
		};
		string goalLine = BuildPovActionGoalSummary(bearer);
		_broadcastHud.UpdateTorchProtagonistCard(
			true,
			Math.Max(1, bearer.TorchGeneration),
			archTag,
			_contentGuard.SanitizeBroadcastText(bearer.Name),
			bearer.Health,
			bearer.SuppliesDays,
			intentChip,
			_contentGuard.SanitizeBroadcastText(bearer.TorchInheritedFromSummary),
			_engine.Torch.Arc.Stage,
			string.Join("  ", _engine.Torch.Bonds.GetTopBonds(3).Select(b => $"{b.ShortPrefix}·{b.TargetName}")),
			goalLine);

		// 诚实状态心声保底：无真 LLM 独白在播时显示真实物理处境，一旦 LLM 独白到来立即无缝替换
		if (!_broadcastHud.HasActivePovLlmSubtitle)
		{
			string foodDesc = bearer.SuppliesDays < 0.6f ? "口粮紧缺" : $"余粮 {bearer.SuppliesDays:F1} 天";
			string statusHint = bearer.Health < 0.45f
				? $"[状态] 负伤（血{bearer.Health * 100f:F0}%），正在{goalLine}"
				: $"[状态] {foodDesc}，当前：{goalLine}";
			_broadcastHud.UpdatePovStateSubtitle(_contentGuard.SanitizeBroadcastText(statusHint));
		}
	}

	private string BuildPovActionGoalSummary(NPCAgent bearer)
	{
		if (_engine == null) return "观察局势";
		if (!bearer.IsAlive) return "已倒下";
		if (bearer.IsBoardedEvacAircraft) return "已在直升机待飞";
		if (bearer.ShelteredInId.HasValue) return "避难所内驻守中";
		if (_engine.TryResolveAgentDesiredDestination(bearer, out float gx, out float gz, out int? targetNpcId, out string label, out _))
		{
			float dist = MathF.Sqrt((gx - bearer.X) * (gx - bearer.X) + (gz - bearer.Z) * (gz - bearer.Z));
			string cleanLabel = string.IsNullOrWhiteSpace(label) ? "目标点" : label;
			if (targetNpcId.HasValue && targetNpcId.Value >= 0 && targetNpcId.Value < _engine.Agents.Count)
				cleanLabel = $"找{_engine.Agents[targetNpcId.Value].Name}";
			return dist > 4f ? $"赴{cleanLabel} · {dist:F0}m" : $"{cleanLabel}现场作业";
		}
		return bearer.CurrentAction switch
		{
			ActionType.HelpOthers => "原地援救身边市民",
			ActionType.HoardSupplies => "筹集并保管口粮",
			ActionType.FortifyShelter => "加固掩体避险",
			ActionType.FleeDanger or ActionType.Evacuate => "远离险区撤离中",
			ActionType.LootSupplies => "寻觅抢占紧缺物资",
			_ => "驻足观察局势动向"
		};
	}

	private void HandleTorchRelayed(TorchRelayRecord relay)
	{
		_autoDirector.TriggerTorchRelayShot(relay.DeathX, relay.DeathZ, relay.ToNpcId, relay.ToX, relay.ToZ);
		var bio = _engine?.Torch.LastRelayBiography;
		string bioLine = bio != null ? $"{bio.OpeningLine} | {bio.TurningLine} | {bio.EndingLine}" : string.Empty;
		_broadcastHud?.ShowTorchRelayBanner(
			relay.FromGeneration,
			_contentGuard.SanitizeBroadcastText(relay.FromNpcName),
			relay.ToGeneration,
			_contentGuard.SanitizeBroadcastText(relay.ToNpcName),
			_contentGuard.SanitizeBroadcastText(relay.EmberMessage),
			bio != null ? _contentGuard.SanitizeBroadcastText(bio.ArcTitle) : string.Empty,
			bioLine);
		_audioManager?.PlayEventSfx("clue_cleared");
	}

	private void HandlePovArcBeat(ArcBeat beat, int bearerNpcId)
	{
		if (beat.EventId <= 0) return;
		var deltas = new List<string>(3);
		if (beat.ResolveDelta != 0) deltas.Add($"意志{(beat.ResolveDelta > 0 ? "+" : "")}{beat.ResolveDelta}");
		if (beat.EmpathyDelta != 0) deltas.Add($"共情{(beat.EmpathyDelta > 0 ? "+" : "")}{beat.EmpathyDelta}");
		if (beat.TrustDelta != 0) deltas.Add($"信念{(beat.TrustDelta > 0 ? "+" : "")}{beat.TrustDelta}");
		string tag = beat.IsReversal ? "心境反转" : ProtagonistArcState.GetStageDisplayName(beat.StageAfter);
		_broadcastHud?.ShowPovArcToast(tag, _contentGuard.SanitizeBroadcastText(beat.Summary), string.Join(" ", deltas));
		_audioManager?.PlayEventSfx("clue_cleared");

		// 真实面对面互动（换线索 / 互助施救 / 抢夺冲突 / 指控）连携唤醒搭档一次对手戏（受 6 轮冷却与 1 次消耗约束）
		if (_engine != null && _engine.LastPovInteractionPeerNpcId >= 0
			&& beat.Kind is ArcEventKind.HelpOther or ArcEventKind.BeHelped or ArcEventKind.LootFood or ArcEventKind.BeLooted
				or ArcEventKind.ExchangeClue or ArcEventKind.WitnessSabotage or ArcEventKind.BeAccused)
		{
			_llmScheduler.TryRegisterPovCoStar(_engine, _engine.LastPovInteractionPeerNpcId, beat.Summary);
		}
	}

	/// <summary>
	/// 方案 B 四类剧情建筑高光演出联动（全文本经 BroadcastContentGuard 清洗，断电严禁压暗全局底光）
	/// </summary>
	private void HandleRelicAwakened(RelicAwakeningBanner banner)
	{
		if (banner == null) return;
		var sanitized = banner with
		{
			CarrierLabel = _contentGuard.SanitizeBroadcastText(banner.CarrierLabel, "遗物载体"),
			DiscovererName = _contentGuard.SanitizeBroadcastText(banner.DiscovererName, "市民"),
			SummaryText = _contentGuard.SanitizeBroadcastText(banner.SummaryText, "遗物信号已唤醒")
		};
		_autoDirector.TriggerRelicAwakeningShot(sanitized);
		_broadcastHud?.ShowRelicAwakeningBanner(sanitized);
		_broadcastBus.Publish(new BroadcastEvent(
			BroadcastEventTier.B_Milestone,
			84,
			"relic_awakened",
			$"第{sanitized.SourceGeneration}代【{sanitized.CarrierLabel}】被 {sanitized.DiscovererName} 唤醒",
			sanitized.DiscovererNpcId,
			sanitized.WorldX,
			sanitized.WorldZ,
			false,
			_broadcastClockSec));
	}

	private void HandleStoryBuildingEvent(StoryBuildingEvent ev)
	{
		if (_engine == null) return;
		string safeLine = _contentGuard.SanitizeBroadcastText(ev.Headline);
		float groundY = _engine.Layout.SampleTerrainHeight(ev.WorldX, ev.WorldZ);

		switch (ev.Kind)
		{
			case StoryBuildingEventKind.PowerOutage:
				_worldRenderer.SetPowerOutageVisual(true);
				_audioManager?.PlayEventSfx("alarm");
				_worldRenderer.SpawnStoryVfx(DisasterVfxType.LightningArc, ev.WorldX, ev.WorldZ, groundY, _cloudCpuLiteMode ? 12f : 24f);
				_broadcastHud?.ShowStoryAlertBanner("全城供电中断", safeLine, isPositive: false, durationSec: 3.0f);
				if (_isBroadcastMode && !_autoDirector.IsYieldedToManual)
					_autoDirector.TriggerStoryCueShot(ev.WorldX, ev.WorldZ, 290f, 2.5f, "变电塔断电抢修");
				break;

			case StoryBuildingEventKind.PowerRestored:
				_worldRenderer.SetPowerOutageVisual(false);
				_audioManager?.PlayEventSfx("clue_cleared");
				_broadcastHud?.ShowStoryAlertBanner("供电已恢复", safeLine, isPositive: true, durationSec: 2.5f);
				break;

			case StoryBuildingEventKind.WorkshopCrafted:
				_audioManager?.PlayEventSfx("clue_cleared");
				_worldRenderer.SpawnStoryVfx(DisasterVfxType.ShockRing, ev.WorldX, ev.WorldZ, groundY, _cloudCpuLiteMode ? 8f : 16f);
				_broadcastHud?.ShowStoryAlertBanner("工坊装备出炉", safeLine, isPositive: true, durationSec: 2.6f);
				if (_isBroadcastMode && !_autoDirector.IsYieldedToManual)
					_autoDirector.TriggerStoryCueShot(ev.WorldX, ev.WorldZ, 138f, 2.5f, "五金工坊强化出炉");
				break;

			case StoryBuildingEventKind.RadarOmenLocked:
				_audioManager?.PlayEventSfx("alarm");
				_broadcastHud?.ShowStoryAlertBanner("海岸雷达锁定前兆", safeLine, isPositive: false, durationSec: 3.0f);
				if (_isBroadcastMode && !_autoDirector.IsYieldedToManual)
					_autoDirector.TriggerStoryCueShot(ev.FocusX, ev.FocusZ, 210f, 3.0f, "雷达锁定外围前兆");
				break;

			case StoryBuildingEventKind.PharmacyDepleted:
				_broadcastHud?.ShowStoryAlertBanner("社区药店告急", safeLine, isPositive: false, durationSec: 2.5f);
				break;

			case StoryBuildingEventKind.SupermarketDepleted:
				_broadcastHud?.ShowStoryAlertBanner("东区超市断粮", safeLine, isPositive: false, durationSec: 2.5f);
				break;

			case StoryBuildingEventKind.WorkshopDepleted:
				_broadcastHud?.ShowStoryAlertBanner("五金工坊耗尽", safeLine, isPositive: false, durationSec: 2.5f);
				break;
		}
	}

	private void ProcessLiveGatewayAndPkTick(float dt)
	{
		if (_engine == null) return;

		if (_liveGateway != null)
		{
			while (_liveGateway.TryDequeueCommand(out var env) && env != null)
			{
				if (!string.IsNullOrWhiteSpace(env.ControlAction))
				{
					ApplyLiveControlAction(env.ControlAction);
					continue;
				}

				if (!string.IsNullOrWhiteSpace(env.GiftTier))
				{
					var side = string.Equals(env.GiftSide, "red", StringComparison.OrdinalIgnoreCase) ? LiveSide.Red : LiveSide.Blue;
					var tier = env.GiftTier.Trim().ToLowerInvariant() switch
					{
						"medium" => LiveGiftTier.Medium,
						"high" => LiveGiftTier.High,
						"title" => LiveGiftTier.Title,
						_ => LiveGiftTier.Small
					};
					var gRes = _livePkEngine.SubmitGift(_engine, env.ViewerId, env.Nickname, side, tier);
					if (gRes.Accepted)
					{
						_telemetryLogger?.LogLiveGift(
							_engine.ElapsedSimHours,
							_engine.RemainingCountdownHours,
							side.ToString(),
							tier.ToString(),
							gRes.Code,
							LivePkEngine.SanitizeViewerNickname(env.Nickname, env.ViewerId),
							gRes.TargetNpcId,
							gRes.PublicMessage);
						HandleLiveActionSideEffects(gRes);
					}
					continue;
				}

				if (!string.IsNullOrWhiteSpace(env.Cmd))
				{
					var cRes = _livePkEngine.SubmitFreeCommand(_engine, _autoDirector, _broadcastSuspectSlots, env.ViewerId, env.Nickname, env.Cmd);
					if (cRes.Accepted)
					{
						if (cRes.Code is "cheer_blue" or "cheer_red" or "vote_cam" or "mystery_voted" or "mystery_changed")
						{
							_broadcastBus.Publish(new BroadcastEvent(
								BroadcastEventTier.B_Milestone, 55, cRes.Code, cRes.PublicMessage, -1, 0f, 0f, false, _broadcastClockSec));
						}
					}
				}
			}
		}

		// 逐条安全消费 v1.5.0-p3 LocalLiveEventGateway（127.0.0.1:18766）入队命令（严格主仿真帧执行）
		if (_localLiveEventGateway != null)
		{
			while (_localLiveEventGateway.TryDequeueCommand(out var gCmd) && gCmd != null)
			{
				switch (gCmd.Kind)
				{
					case LiveGatewayCommandKind.L0Vote:
						if (_nextRoundBallot.SubmitVote(gCmd.ViewerId, gCmd.CategoryOrType, gCmd.ValueOrTip, out _, out string voteMsg))
						{
							_broadcastBus.Publish(new BroadcastEvent(
								BroadcastEventTier.C_Faction, 50, "l0_vote", _contentGuard.SanitizeBroadcastText(voteMsg), -1, 0f, 0f, false, _broadcastClockSec));
						}
						break;
					case LiveGatewayCommandKind.L0Predict:
						_predictionBook.SubmitPrediction(
							_engine.RemainingCountdownHours, gCmd.ViewerId, gCmd.Nickname, gCmd.CategoryOrType, gCmd.TargetNpcId, _contentGuard, out _, out _);
						break;
					case LiveGatewayCommandKind.L1Event:
						var l1Res = _l1EventEngine.ApplyEvent(
							_engine, _contentGuard, _broadcastBus, gCmd.EventId, gCmd.CategoryOrType, gCmd.TargetNpcId, gCmd.ValueOrTip, _broadcastClockSec);
						if (l1Res.Accepted)
						{
							_telemetryLogger?.LogLiveGift(
								_engine.ElapsedSimHours, _engine.RemainingCountdownHours,
								"Env", "L1", l1Res.Code, "观众互动", gCmd.TargetNpcId, l1Res.Message);
						}
						break;
					case LiveGatewayCommandKind.L0Focus:
						HandleViewerLowPriorityFocus(gCmd.TargetNpcId, gCmd.ValueOrTip);
						break;
					case LiveGatewayCommandKind.AdminCommand:
						HandleLocalAdminCommand(gCmd.CategoryOrType, gCmd.ValueOrTip);
						break;
				}
			}
		}

		var pkEvents = _livePkEngine.Tick(_engine, dt);
		for (int i = 0; i < pkEvents.Count; i++)
			HandleLiveActionSideEffects(pkEvents[i]);

		_liveStatePushAccum += dt;
		if (_liveGateway != null && _liveStatePushAccum >= 0.45f)
		{
			_liveStatePushAccum = 0f;
			var ls = _livePkEngine.BuildHudSnapshot();
			string stateJson = System.Text.Json.JsonSerializer.Serialize(new
			{
				ok = true,
				disaster = _activeDisasterTitle,
				countdownHours = MathF.Round(_engine.RemainingCountdownHours, 1),
				alive = _engine.AliveCount,
				total = _engine.Agents.Count,
				helipadFuel = MathF.Round(_engine.Helipad.FuelPercent, 1),
				tugBlue = ls.TugBlueVotes,
				tugRed = ls.TugRedVotes,
				tugRemainSec = MathF.Ceiling(ls.TugRemainSec),
				mysteryLocked = ls.MysteryLocked,
				mysteryLockReason = ls.MysteryLockReason,
				suspects = _broadcastSuspectSlots.Select((s, idx) => new
				{
					slot = s.SlotNumber,
					name = s.DisplayName,
					job = s.Occupation,
					votes = idx < ls.MysterySlotVotes.Count ? ls.MysterySlotVotes[idx] : 0
				}).ToArray(),
				activeClash = ls.ActiveClash.ToString(),
				activeClashBanner = ls.ActiveClashBanner,
				activeClashRemainSec = MathF.Ceiling(ls.ActiveClashRemainSec),
				skyEyeActive = ls.SkyEyeActive,
				skyEyeRemainSec = MathF.Ceiling(ls.SkyEyeRemainSec),
				sponsored = ls.SponsoredCount,
				sponsoredBlue = ls.BlueSponsoredCount,
				sponsoredRed = ls.RedSponsoredCount
			});
			_liveGateway.UpdateStateSnapshotJson(stateJson);
		}
	}

	private string BuildLocalLiveGatewayHealthJson()
	{
		var l1 = _l1EventEngine.GetStatusSnapshot();
		var livingAgents = _engine == null
			? Array.Empty<object>()
			: _engine.Agents
				.Where(a => a.IsAlive)
				.Select(a => (object)new { id = a.Id, name = a.Name })
				.ToArray();
		return System.Text.Json.JsonSerializer.Serialize(new
		{
			ok = true,
			status = "running",
			l1Enabled = l1.Enabled,
			l0Votes = _nextRoundBallot.GetSummary(),
			l0Predictions = _predictionBook.ParticipantCount,
			l1RemainingQuota = l1.RemainingQuota,
			l1GlobalCooldownRemainSec = MathF.Ceiling(l1.GlobalCooldownRemainSec),
			l1CategoryCooldownRemainSec = l1.CategoryCooldownRemainSec,
			alive = _engine?.AliveCount ?? 0,
			total = _engine?.Agents.Count ?? 0,
			disaster = _activeDisasterTitle,
			countdownHours = _engine != null ? MathF.Round(_engine.RemainingCountdownHours, 1) : 0f,
			povEnabled = _engine?.Torch.IsActive ?? false,
			agents = livingAgents
		});
	}

	private void HandleViewerLowPriorityFocus(int targetNpcId, string targetName)
	{
		if (_engine == null) return;
		NPCAgent? target = null;
		if (targetNpcId >= 0 && targetNpcId < _engine.Agents.Count && _engine.Agents[targetNpcId].IsAlive)
		{
			target = _engine.Agents[targetNpcId];
		}
		else if (!string.IsNullOrWhiteSpace(targetName))
		{
			string q = _contentGuard.SanitizeBroadcastText(targetName, string.Empty).Trim();
			if (!string.IsNullOrWhiteSpace(q))
			{
				target = _engine.Agents.FirstOrDefault(a => a.IsAlive && string.Equals(a.Name, q, StringComparison.OrdinalIgnoreCase))
					?? _engine.Agents.FirstOrDefault(a => a.IsAlive && a.Name.Contains(q, StringComparison.OrdinalIgnoreCase));
			}
		}

		if (target == null) return;
		_autoDirector.RequestViewerLowPriorityFocus(target.Id, target.Name, target.X, target.Z);
	}

	private void HandleLocalAdminCommand(string action, string rawValue)
	{
		if (_engine == null) return;
		string act = (action ?? string.Empty).Trim().ToLowerInvariant();
		string val = (rawValue ?? string.Empty).Trim();
		switch (act)
		{
			case "cam":
				switch (val.ToLowerInvariant())
				{
					case "overview":
						_autoDirector.NotifyManualPanStarted();
						_camera.ResetView(_engine.Config.MapSizeMeters);
						break;
					case "resume":
						_autoDirector.ResumeImmediately();
						break;
					case "pause":
						_autoDirector.NotifyManualPanStarted();
						break;
					case "pov":
						_autoDirector.TogglePovFollowMode();
						break;
					case "helipad":
						_autoDirector.TriggerStoryCueShot(_engine.Helipad.X, _engine.Helipad.Z, 128f, 4.0f, "房主切镜·停机坪");
						break;
				}
				break;
			case "say":
				// 仅作为顶部合规公告展示，严禁注入 LLM Prompt 或改动任何仿真状态
				string safeMsg = _contentGuard.SanitizeBroadcastText(val, string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
				if (safeMsg.Length > 60) safeMsg = safeMsg[..60];
				if (!string.IsNullOrWhiteSpace(safeMsg))
				{
					_broadcastHud?.ShowStoryAlertBanner("房主公告", safeMsg, isPositive: true, durationSec: 4.0f);
					_broadcastBus.Publish(new BroadcastEvent(
						BroadcastEventTier.B_Milestone, 70, "admin_say", safeMsg, -1, 0f, 0f, false, _broadcastClockSec));
				}
				break;
			case "disaster":
				string normCat = val.ToLowerInvariant();
				if (normCat is "mixed" or "natural" or "kaiju" or "other")
				{
					_adminNextDisasterCategory = normCat;
					_broadcastHud?.ShowStoryAlertBanner("下局灾种预设", $"已设定下局分类：{normCat}", isPositive: true, durationSec: 2.8f);
				}
				break;
			case "next":
				string nextCat = val.ToLowerInvariant();
				if (nextCat is "mixed" or "natural" or "kaiju" or "other")
					_adminNextDisasterCategory = nextCat;
				StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster?.Selected ?? 0);
				break;
		}
	}

	private void HandleLiveActionSideEffects(LiveActionResult res)
	{
		if (_engine == null) return;
		var tier = (res.GiftTier == LiveGiftTier.High || res.Code is "thunder_hit" or "intercept_thunder" or "intercept_skyeye")
			? BroadcastEventTier.A_Drama
			: BroadcastEventTier.B_Milestone;

		float wx = _engine.Helipad.X;
		float wz = _engine.Helipad.Z;
		if (res.TargetNpcId >= 0 && res.TargetNpcId < _engine.Agents.Count)
		{
			var target = _engine.Agents[res.TargetNpcId];
			wx = target.X;
			wz = target.Z;
			if (res.TriggerP0ZeroCost)
				_llmScheduler.EnqueueLiveSponsorP0Response(target.Id, res.PublicMessage);
			if (res.CutCameraCloseup && _isBroadcastMode)
				_selectedNpcId = target.Id;
		}

		if (tier == BroadcastEventTier.A_Drama)
			_audioManager?.PlayEventSfx("alert_ping");
		_broadcastBus.Publish(new BroadcastEvent(
			tier, tier == BroadcastEventTier.A_Drama ? 88 : 65, res.Code, res.PublicMessage,
			res.TargetNpcId, wx, wz, res.CutCameraCloseup, _broadcastClockSec));
	}

	private void ApplyLiveControlAction(string action)
	{
		switch (action.Trim().ToLowerInvariant())
		{
			case "resume_director":
				_autoDirector.ResumeImmediately();
				break;
			case "pause_director":
				_autoDirector.NotifyManualPanStarted();
				break;
			case "overview":
				if (_engine != null)
				{
					_autoDirector.NotifyManualPanStarted();
					_camera.ResetView(_engine.Config.MapSizeMeters);
				}
				break;
			case "restart_run":
				StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
				break;
		}
	}

	private void TriggerBroadcastCommentary()
	{
		if (_engine == null || _broadcastHud == null) return;
		var recentEvents = _broadcastBus.RecentHighEvents;
		string fallbackLine = BroadcastStateBuilder.BuildRuleBasedNarration(_engine, recentEvents);

		// 本地/Mock 模式零开销规则模板旁白（严格 0 扣时，不占用本地单槽 KV Prefix Cache！）
		if (_llmScheduler.Mode != LLMRunMode.CloudApi)
		{
			_broadcastHud.SetNarration(fallbackLine);
			return;
		}

		_commentaryInFlight = true;
		var snap = BroadcastStateBuilder.BuildSnapshot(_engine, _activeDisasterTitle, _broadcastSuspectSlots, 0, DateTimeOffset.Now);
		var eventLines = recentEvents.Take(3).Select(e => e.FormattedHeadline).ToList();
		string l0Summary = $"{snap.DisasterTitle} | {snap.SituationLineZh}";

		_ = System.Threading.Tasks.Task.Run(async () =>
		{
			try
			{
				string? line = await _llmScheduler.Client.GenerateBroadcastCommentaryAsync(
					l0Summary, eventLines, bilingual: false, LLMTrack.CloudHighQuality);
				Callable.From(() =>
				{
					_commentaryInFlight = false;
					_broadcastHud?.SetNarration(!string.IsNullOrWhiteSpace(line) ? line : fallbackLine);
				}).CallDeferred();
			}
			catch
			{
				Callable.From(() =>
				{
					_commentaryInFlight = false;
					_broadcastHud?.SetNarration(fallbackLine);
				}).CallDeferred();
			}
		});
	}

	/// <summary>
	/// 镜头平滑跟拍锁定目标（同帧插值零滞后锁定，乘车高速行驶同样丝滑如 144Hz 轨拍，同时保持右键旋转与滚轮缩放自由）
	/// </summary>
	private void UpdateCameraFollow(float dt, float renderAlpha)
	{
		if (!_followSelectedNpc || _engine == null) return;
		if (_selectedNpcId < 0 || _selectedNpcId >= _engine.Agents.Count)
		{
			_followSelectedNpc = false;
			return;
		}

		var (ix, iz, groundY, _) = _worldRenderer.SampleInterpolatedFocusTarget(_engine, _selectedNpcId, renderAlpha);
		Vector3 desired = new(ix, groundY + 0.8f, iz);
		float planarDist = new Vector2(_camera.FocusTarget.X - desired.X, _camera.FocusTarget.Z - desired.Z).Length();
		if (planarDist < 1.2f)
		{
			_camera.FocusTarget = desired;
		}
		else
		{
			float alpha = 1f - Mathf.Exp(-14f * Mathf.Max(dt, 0.001f));
			_camera.FocusTarget = _camera.FocusTarget.Lerp(desired, alpha);
		}
		_camera.UpdateTransform();
	}

	private void HandleStreamThinkingUpdate(StreamThinkingArgs evt)
	{
		if (evt.IsFinished)
		{
			if (_streamingNpcId == evt.NpcId)
			{
				_streamingNpcId = -1;
				_streamingMonologue = string.Empty;
				_streamingSpeech = string.Empty;
			}
			if (_lblStreamThinkingBar != null)
				_lblStreamThinkingBar.Text = "⚡ 单人流式就绪：等待下一位独立灵魂开始实时思考...";
			return;
		}

		_streamingNpcId = evt.NpcId;
		_streamingMonologue = evt.PartialMonologue;
		_streamingSpeech = evt.PartialSpeech;

		// 1. 纯净观演模式下不在城景里弹 3D 大气泡（保持画面整洁）；科研 UI 模式下保留流式头顶气泡
		if (!_isBroadcastMode)
		{
			_bubblePool.ShowStreamingBubble(evt.NpcId, evt.NpcName, evt.Occupation, evt.IsKol, evt.PartialMonologue, evt.PartialSpeech);
		}
		else if (!string.IsNullOrWhiteSpace(evt.PartialMonologue) && evt.PartialMonologue.Trim().Length >= 4 && !evt.PartialMonologue.Contains("正在独立研判", StringComparison.Ordinal))
		{
			// 观演模式下流式思考完结或已有完整短念头时在头顶轻柔冒泡（不刷“正在研判”占位语）
			if (evt.IsFinished)
				_thoughtBubblePool?.ShowThought(evt.NpcId, evt.PartialMonologue, evt.NpcId == _selectedNpcId);
		}

		// 主角专属「内心 OS × 开口发言」双轨特写字幕（严格经合规清洗，非主角不占用此栏）
		if (_isBroadcastMode && _engine != null && _engine.Torch.IsActive && evt.NpcId == _engine.Torch.CurrentBearerNpcId)
		{
			string cleanMono = evt.PartialMonologue.Contains("正在独立研判", StringComparison.Ordinal)
				? "正在权衡眼前局势与去留..."
				: _contentGuard.SanitizeBroadcastText(evt.PartialMonologue);
			string cleanSp = _contentGuard.SanitizeBroadcastText(evt.PartialSpeech);
			if (!string.IsNullOrWhiteSpace(cleanMono) || !string.IsNullOrWhiteSpace(cleanSp))
			{
				_broadcastHud?.UpdatePovDualSubtitle(true, cleanMono, cleanSp);
				if (!evt.PartialMonologue.Contains("正在独立研判", StringComparison.Ordinal) && cleanMono.Length >= 4)
					_thoughtBubblePool?.ShowThought(evt.NpcId, cleanMono, isPriority: true);
			}
		}

		// 2. 实时逐字更新底部广场顶部的流式思考呼吸栏
		if (_lblStreamThinkingBar != null)
		{
			string livePiece = !string.IsNullOrWhiteSpace(evt.PartialSpeech)
				? $"💬 「{evt.PartialSpeech}▍」"
				: (!string.IsNullOrWhiteSpace(evt.PartialMonologue) ? $"💭 {evt.PartialMonologue}▍" : "正在自主分析路线、线索与策略▍");
			string tag = evt.IsKol ? $"👑{evt.NpcName}({evt.Occupation})" : $"{evt.NpcName}({evt.Occupation})";
			_lblStreamThinkingBar.Text = $"⚡ 实时流式思考：{tag} ▸ {livePiece}";
		}

		if (evt.NpcId == _selectedNpcId)
			RefreshHudText();
	}

	private void HandleNpcSpeech(SpeechEventArgs evt)
	{
		bool isFocused = evt.NpcId == _selectedNpcId || evt.SourcePriority == TriggerPriority.P0_PlayerSelected;
		_lastFocalSpeakerId = evt.NpcId;
		_autoDirector.NotifyNpcSpoke(evt.NpcId);
		if (!_isBroadcastMode)
		{
			_bubblePool.ShowBubble(
				evt.NpcId, evt.NpcName, evt.Role, evt.SpeechBubble, isFocused,
				evt.IsKol, evt.IsPlayerAppointedKol, evt.Ideology, evt.FollowerCount,
				evt.Occupation, evt.DoctrineTitle, evt.ReplyToName, evt.StickerId);
		}
		else
		{
			string safeSpeech = _contentGuard.SanitizeBroadcastText(evt.SpeechBubble);
			bool povActive = _engine != null && _engine.Torch.IsActive;
			bool isPovBearer = povActive && evt.NpcId == _engine!.Torch.CurrentBearerNpcId;
			bool isCoStarToPov = povActive && !isPovBearer && evt.ReplyToNpcId == _engine!.Torch.CurrentBearerNpcId;
			_broadcastHud?.PushNpcSpeechBubble(evt.NpcId, evt.NpcName, evt.Occupation, evt.IsKol, safeSpeech, isCoStarToPov);
			if (!string.IsNullOrWhiteSpace(evt.InnerMonologue))
				_thoughtBubblePool?.ShowThought(evt.NpcId, _contentGuard.SanitizeBroadcastText(evt.InnerMonologue), isFocused || isPovBearer);
			if (isPovBearer)
			{
				_broadcastHud?.UpdatePovDualSubtitle(true, _contentGuard.SanitizeBroadcastText(evt.InnerMonologue), safeSpeech);
				if (evt.ReplyToNpcId is int rId && rId >= 0 && rId < _engine!.Agents.Count)
				{
					string targetName = _contentGuard.SanitizeBroadcastText(_engine.Agents[rId].Name);
					_broadcastHud?.UpdatePovExchangeLine($"{_contentGuard.SanitizeBroadcastText(evt.NpcName)} ↪ {targetName}：“{safeSpeech}”");
				}
			}
			else if (isCoStarToPov)
			{
				int bearerId = _engine!.Torch.CurrentBearerNpcId;
				string bearerName = bearerId >= 0 && bearerId < _engine.Agents.Count
					? _contentGuard.SanitizeBroadcastText(_engine.Agents[bearerId].Name)
					: "主角";
				_broadcastHud?.UpdatePovExchangeLine($"{_contentGuard.SanitizeBroadcastText(evt.NpcName)} ↩ {bearerName}：“{safeSpeech}”");
			}
		}
		AppendChatFeedRow(evt);

		// 电影大字幕严格过滤：仅收录导播锁定焦点人物、KOL 或 P0 事件当事人发言，杜绝满屏字幕刷屏
		bool subtitleEligible = isFocused || evt.IsKol || evt.SourcePriority == TriggerPriority.P0_PlayerSelected;
		string speakerLabel = evt.IsKol ? $"★{evt.NpcName}" : evt.NpcName;
		_subtitleQueue.TryEnqueue(evt.NpcId, speakerLabel, evt.SpeechBubble, subtitleEligible);

		if (_isPreloading)
		{
			string line = $"✓ {evt.NpcName}({evt.Occupation})：「{evt.SpeechBubble}」";
			_preloadRecentAwakenings.Insert(0, line);
			if (_preloadRecentAwakenings.Count > 4)
				_preloadRecentAwakenings.RemoveAt(_preloadRecentAwakenings.Count - 1);
		}
		if (evt.NpcId == _selectedNpcId)
			RefreshHudText();
	}

	private void HandleDynamicDisasterInstalled(string disasterTitle, string coverageSummary)
	{
		_activeDisasterTitle = disasterTitle;
		if (_engine != null)
		{
			// 动态原创灾难落定后立即切换全城地形/屋顶/路缘/车辆/天空雾效至对应微缩战场色系！
			_worldRenderer.ApplyBiomeTheme(MiniatureBattlefieldConfig.ResolveBiomeTheme(_engine.Disasters));
		}
		if (_lblStreamThinkingBar != null)
			_lblStreamThinkingBar.Text = $"🌍 本局原创灾变确立：【{disasterTitle}】({coverageSummary}) — 正在生成隐藏危机谜题...";
		RefreshHudText();
	}

	private int GetSelectedPureAiPopulation() => _optScale?.Selected switch
	{
		1 => 40,
		2 => 50,
		3 => _customEnvPopulation ?? 24,
		_ => 24
	};

	/// <summary>
	/// 从环境变量 POPULATION_COUNT 解析开局初始化人数（支持 10~50 任意整数；未设置或非法值返回 null 回退默认 24 人）
	/// </summary>
	private static int? ResolvePopulationCountFromEnv()
	{
		string? raw = System.Environment.GetEnvironmentVariable("POPULATION_COUNT");
		if (string.IsNullOrWhiteSpace(raw)) return null;
		if (!int.TryParse(raw.Trim(), out int parsed)) return null;
		return Math.Clamp(parsed, 10, 50);
	}

	private int GetSelectedMaxKols() => _optMaxKols?.Selected switch
	{
		0 => 3,
		2 => 8,
		3 => 12,
		_ => 5
	};

	private DisasterIntensityPreset GetSelectedIntensityPreset() => _optIntensity?.Selected switch
	{
		1 => DisasterIntensityPreset.AbyssTier4,
		2 => DisasterIntensityPreset.StandardEvolution,
		3 => DisasterIntensityPreset.FullRandom,
		_ => DisasterIntensityPreset.HighRiskApocalypse
	};

	private SaboteurMode GetSelectedSaboteurMode() => _optSaboteurMode?.Selected switch
	{
		1 => SaboteurMode.RandomOneToTwo,
		2 => SaboteurMode.FixedTwo,
		_ => SaboteurMode.Off
	};

	private ProtagonistArchetype GetSelectedPovArchetype() => _optPovArchetype?.Selected switch
	{
		1 => ProtagonistArchetype.Random,
		2 => ProtagonistArchetype.SelflessMedic,
		3 => ProtagonistArchetype.PragmaticEngineer,
		4 => ProtagonistArchetype.ShrewdHoarder,
		5 => ProtagonistArchetype.ParanoidWhistleblower,
		6 => ProtagonistArchetype.VeteranElder,
		7 => ProtagonistArchetype.RecklessYouth,
		_ => ProtagonistArchetype.None
	};

	private static int ResolvePovArchetypeDropdownIndexFromEnv() =>
		ProtagonistArchetypeSpec.ParseFromEnv(System.Environment.GetEnvironmentVariable("POV_ARCHETYPE")) switch
		{
			ProtagonistArchetype.Random => 1,
			ProtagonistArchetype.SelflessMedic => 2,
			ProtagonistArchetype.PragmaticEngineer => 3,
			ProtagonistArchetype.ShrewdHoarder => 4,
			ProtagonistArchetype.ParanoidWhistleblower => 5,
			ProtagonistArchetype.VeteranElder => 6,
			ProtagonistArchetype.RecklessYouth => 7,
			_ => 0
		};

	/// <summary>
	/// 从环境变量 SABOTEUR_MODE 解析开局默认内奸模式（off / random / fixed2），免每次启动手动下拉选择
	/// </summary>
	private static int ResolveSaboteurModeIndexFromEnv()
	{
		string? raw = System.Environment.GetEnvironmentVariable("SABOTEUR_MODE");
		if (string.IsNullOrWhiteSpace(raw)) return 0;
		return raw.Trim().ToLowerInvariant() switch
		{
			"1" or "random" or "random1to2" or "randomonetotwo" or "1-2" or "1~2" => 1,
			"2" or "fixed" or "fixed2" or "fixedtwo" => 2,
			_ => 0
		};
	}

	/// <summary>
	/// 从环境变量 SABOTEUR_REVEAL 解析开局默认是否开启观察者透视身份剧透（1/true/yes/on）
	/// </summary>
	/// <summary>
	/// 从环境变量 DISASTER_CATEGORY 解析启动默认灾害大类（mixed / natural / kaiju / other），免每次启动手动下拉选择
	/// </summary>
	private static int ResolveDisasterDropdownIndexFromEnv()
	{
		// 若指定了具体 DISASTER_TYPE，优先映射到下拉对应项方便 UI 同步展示
		string? specific = System.Environment.GetEnvironmentVariable("DISASTER_TYPE");
		if (!string.IsNullOrWhiteSpace(specific))
		{
			switch (specific.Trim().ToLowerInvariant())
			{
				case "fire": case "火灾": case "特大火灾": return 2;
				case "plague": case "瘟疫": case "致命瘟疫": return 3;
				case "zombie": case "丧尸": case "僵尸": case "僵尸潮": return 4;
				case "alien": case "外星": case "外星人": case "外星入侵": return 5;
				case "war": case "战争": case "轰炸": return 6;
				case "fire_plague": case "火灾+瘟疫": return 7;
				case "kaiju_titan": case "dino": case "巨蜥": case "核能巨蜥": return 9;
				case "kaiju_ape": case "yeti": case "巨猿": case "泰坦巨猿": return 10;
				case "kaiju_dragon": case "dragon": case "翼皇": case "灾厄翼皇": return 11;
				case "kaiju_worm": case "worm": case "squidle": case "钻地兽": case "地脉钻地兽": case "触手兽": case "深渊触手兽": return 12;
				case "kaiju_brood": case "brood": case "armabee": case "母巢兽": case "深渊母巢兽": return 13;
				case "kaiju_duo": case "duo": case "双兽": case "海空夹击": return 14;
			}
		}

		var cat = RandomDisasterFactory.ParseCategoryFromEnv(System.Environment.GetEnvironmentVariable("DISASTER_CATEGORY"));
		return cat switch
		{
			DisasterCategoryPreset.Natural => 15,
			DisasterCategoryPreset.Kaiju => 8,
			DisasterCategoryPreset.Other => 16,
			DisasterCategoryPreset.BroadcastSafe => 17,
			_ => 0
		};
	}

	private static int ResolveIntensityDropdownIndexFromEnv() =>
		(int)RandomDisasterFactory.ParseIntensityFromEnv(System.Environment.GetEnvironmentVariable("DISASTER_INTENSITY"));

	/// <summary>
	/// 从环境变量 AUTO_NEXT_ROUND 解析观演直播模式是否自动动态结算并连播下一场灾难（默认 true；设 0/false/off 关闭）
	/// </summary>
	private static bool ResolveAutoNextRoundFromEnv()
	{
		string? raw = System.Environment.GetEnvironmentVariable("AUTO_NEXT_ROUND");
		if (string.IsNullOrWhiteSpace(raw)) return true;
		return raw.Trim().ToLowerInvariant() is not ("0" or "false" or "no" or "off");
	}

	/// <summary>
	/// 从环境变量 INTERMISSION_RECAP_SEC 解析局间自动复盘幕间停留秒数（默认 25s；设 0 直接跳过切局）
	/// </summary>
	private static float ResolveIntermissionRecapSecFromEnv()
	{
		string? raw = System.Environment.GetEnvironmentVariable("INTERMISSION_RECAP_SEC");
		if (string.IsNullOrWhiteSpace(raw)) return 25.0f;
		if (float.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float sec))
			return Math.Clamp(sec, 0f, 120f);
		return 25.0f;
	}

	private static bool ResolveSaboteurRevealFromEnv()
	{
		string? raw = System.Environment.GetEnvironmentVariable("SABOTEUR_REVEAL");
		if (string.IsNullOrWhiteSpace(raw)) return false;
		return raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
	}

	private void StartNewSimulation(int pureAiPopulation, int disasterIdx)
	{
		// 若上一局尚未终局便手动开新局，安全补写 ManualAbort 汇总行（0 次思考则内部自动忽略）
		if (_engine != null && _telemetryLogger != null)
			FinalizeTelemetryRun(manualAbort: !_engine.IsCompleted);

		int seed = Random.Shared.Next(1000, 9999);
		int maxKols = GetSelectedMaxKols();
		// 消费 L0 下局投票胜出配置（仅在存在明确非平票投票时覆盖下拉默认值，零票/平票保持原配置）
		var ballot = _nextRoundBallot.ResolveWinningConfig();
		_nextRoundBallot.ResetForNextRound();
		_predictionBook.ResetForNextRound();
		_l1EventEngine.ResetForNextRound();

		var intensityPreset = ballot.HasIntensityVote
			? ballot.DisasterIntensity switch
			{
				"abyss" => DisasterIntensityPreset.AbyssTier4,
				"standard" => DisasterIntensityPreset.StandardEvolution,
				_ => DisasterIntensityPreset.HighRiskApocalypse
			}
			: GetSelectedIntensityPreset();
		var saboteurMode = ballot.HasSaboteurVote
			? ballot.SaboteurMode switch
			{
				"random" => SaboteurMode.RandomOneToTwo,
				"fixed2" => SaboteurMode.FixedTwo,
				_ => SaboteurMode.Off
			}
			: GetSelectedSaboteurMode();
		var basePov = ballot.HasPovVote
			? ProtagonistArchetypeSpec.ParseFromEnv(ballot.PovArchetype)
			: GetSelectedPovArchetype();
		var resolvedPovArchetype = _livePkEngine.ResolveWinningPovArchetype(basePov);
		_livePkEngine.ClearPovArchetypeVotes();
		var cfg = WorldScaleConfig.CreatePureAiTown(pureAiPopulation, seed, maxKols, intensityPreset, saboteurMode);
		cfg.PovArchetype = resolvedPovArchetype;
		cfg.EnableIdlePerformance = _chkIdlePerformance == null || _chkIdlePerformance.ButtonPressed;
		cfg.LiveBroadcastMode = _isBroadcastMode;
		cfg.PreDisasterTimeScale = WorldScaleConfig.ResolvePreDisasterTimeScale(
			isLiveMode: _isBroadcastMode,
			rawOverride: System.Environment.GetEnvironmentVariable("LIVE_PRE_DISASTER_TIME_SCALE"));
		cfg.PostDisasterTargetMinutes = WorldScaleConfig.ResolvePostDisasterTargetMinutes(
			isLiveMode: _isBroadcastMode,
			rawOverride: System.Environment.GetEnvironmentVariable("LIVE_POST_DISASTER_TARGET_MINUTES"));

		bool useAiOriginalDisaster = disasterIdx == 0 && !ballot.HasCategoryVote;
		IDisasterModule[] modules;
		string? adminCat = _adminNextDisasterCategory;
		_adminNextDisasterCategory = null;
		// 若 .bat 指定了 DISASTER_TYPE 具体灾种（如 tsunami / blizzard / nuke / kaiju_duo），启动首局直接精确锁定该灾种
		if (!_envDisasterTypeUsed && !string.IsNullOrWhiteSpace(_envDisasterTypeKey)
			&& RandomDisasterFactory.TryCreateBySpecificTypeKey(_envDisasterTypeKey, seed, intensityPreset, out var specificMods))
		{
			_envDisasterTypeUsed = true;
			useAiOriginalDisaster = false;
			modules = specificMods;
		}
		else if (!string.IsNullOrWhiteSpace(adminCat) || ballot.HasCategoryVote)
		{
			useAiOriginalDisaster = false;
			string chosenCategory = !string.IsNullOrWhiteSpace(adminCat) ? adminCat : ballot.DisasterCategory;
			modules = chosenCategory switch
			{
				"natural" => RandomDisasterFactory.CreateRandomDisasterSetByCategory(seed, intensityPreset, DisasterCategoryPreset.Natural, includeClassicDisasters: true),
				"kaiju" => new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: intensityPreset == DisasterIntensityPreset.AbyssTier4) },
				"other" => RandomDisasterFactory.CreateRandomDisasterSetByCategory(seed, intensityPreset, DisasterCategoryPreset.Other, includeClassicDisasters: true),
				_ => RandomDisasterFactory.CreateRandomDisasterSet(seed, intensityPreset, includeClassicDisasters: true)
			};
			RandomDisasterFactory.ApplyIntensityPresetToModules(modules, intensityPreset, seed);
		}
		else
		{
			modules = disasterIdx switch
			{
				0 => RandomDisasterFactory.CreateRandomDisasterSet(seed, intensityPreset, includeClassicDisasters: true),
				1 => RandomDisasterFactory.CreateRandomDisasterSet(seed, intensityPreset, includeClassicDisasters: true),
				2 => new IDisasterModule[] { new FireDisasterModule() },
				3 => new IDisasterModule[] { new PlagueDisasterModule() },
				4 => new IDisasterModule[] { new ZombieDisasterModule() },
				5 => new IDisasterModule[] { new AlienInvasionModule() },
				6 => new IDisasterModule[] { new WarBombingModule() },
				7 => new IDisasterModule[] { new FireDisasterModule(), new PlagueDisasterModule() },
				8 => new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: intensityPreset == DisasterIntensityPreset.AbyssTier4 || (intensityPreset == DisasterIntensityPreset.HighRiskApocalypse && seed % 2 == 0)) },
				9 => new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, forcedArchetype: KaijuArchetypeId.BreathTitan) },
				10 => new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, forcedArchetype: KaijuArchetypeId.ApexBrawler) },
				11 => new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, forcedArchetype: KaijuArchetypeId.SkySovereign) },
				12 => new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, forcedArchetype: KaijuArchetypeId.SubterraneanWorm) },
				13 => new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: false, forcedArchetype: KaijuArchetypeId.BroodMatriarch) },
				14 => new IDisasterModule[] { new KaijuInvasionModule(seed, dualMode: true, forcedArchetype: KaijuArchetypeId.BreathTitan, forcedSecondaryArchetype: KaijuArchetypeId.SkySovereign) },
				15 => RandomDisasterFactory.CreateRandomDisasterSetByCategory(seed, intensityPreset, DisasterCategoryPreset.Natural, includeClassicDisasters: true),
				16 => RandomDisasterFactory.CreateRandomDisasterSetByCategory(seed, intensityPreset, DisasterCategoryPreset.Other, includeClassicDisasters: true),
				17 => RandomDisasterFactory.CreateRandomDisasterSetByCategory(seed, intensityPreset, DisasterCategoryPreset.BroadcastSafe, includeClassicDisasters: true),
				_ => RandomDisasterFactory.CreateRandomDisasterSet(seed, intensityPreset, includeClassicDisasters: true)
			};
			RandomDisasterFactory.ApplyIntensityPresetToModules(modules, intensityPreset, seed);
		}
		_llmScheduler.AutoGenerateDynamicDisaster = useAiOriginalDisaster;
		_activeDisasterTitle = useAiOriginalDisaster
			? "🤖AI构筑未知灾变中..."
			: string.Join(" + ", modules.Select(m => m.Name));

		_engine = new SimulationEngine(cfg, _lineageStore, modules)
		{
			ArchiveLibrary = _archiveLibrary,
			RelicBank = _relicBank,
			TorchBank = _torchBank
		};
		_engine.LoadWorldRelicsFromBank();
		_engine.InitializePovTorch();
		_engine.OnTorchRelayed += HandleTorchRelayed;
		_engine.OnPovArcBeatTriggered += HandlePovArcBeat;
		_engine.OnRelicAwakened += HandleRelicAwakened;
		_engine.OnStoryBuildingEvent += HandleStoryBuildingEvent;
		_livePkEngine.ResetForNewRun();
		_livePkEngine.ReloadRules(System.IO.Path.Combine(_dataDir, "live_pk_rules.json"));
		_inspectedRelic = null;
		WorldAndTrafficRenderer.ResetNpcFootSmoothing();
		_worldRenderer.ResetVisualInterpolation();
		_crowdRenderer.ResetVisualInterpolation();
		_genes = AppearanceGeneHelper.GenerateAll(seed, _engine.Agents);
		_selectedNpcId = _engine.Torch.IsActive ? _engine.Torch.CurrentBearerNpcId : 0;
		_followSelectedNpc = false;
		_endgameShown = false;
		_paused = false;
		_simAccum = 0f;
		_lastWallClockTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		_postDisasterWallClockDebtSec = 0f;
		_btnPause.Text = "⏸ 暂停";
		_btnShowEndgame.Visible = false;
		_endgameBackdrop.Visible = false;
		if (_evolutionBackdrop != null) _evolutionBackdrop.Visible = false;
		if (_libraryBackdrop != null) _libraryBackdrop.Visible = false;
		if (_crisisBackdrop != null) _crisisBackdrop.Visible = false;
		_streamingNpcId = -1;
		_streamingMonologue = string.Empty;
		_streamingSpeech = string.Empty;
		_newsQueue.Clear();
		_activeNews = null;
		_newsTimerSec = 0f;
		_newsBannerPanel.Visible = false;

		_bubblePool.ClearAll();
		_thoughtBubblePool?.ClearAll();
		if (_chatFeedList != null)
		{
			foreach (Node child in _chatFeedList.GetChildren())
				child.QueueFree();
		}
		if (_lblStreamThinkingBar != null)
			_lblStreamThinkingBar.Text = useAiOriginalDisaster
				? "🤖 正在由本地大模型自由原创本局全新灾难与空间覆盖形态（离线自动切 14+ 原型随机池）..."
				: "⚡ 正在动态随机生成本局隐藏危机谜题并开启单人流式推演...";
		_llmScheduler.LatestSceneImageBase64 = null;
		_llmScheduler.ResetForNewSimulation(_engine);
		ApplySelectedLlmTrack(_optLlmTrack.Selected);

		var (modelName, providerMode) = ResolveTelemetryModelIdentity();
		string logDir = string.IsNullOrWhiteSpace(_telemetryDir)
			? ResolveTelemetryDir(string.IsNullOrWhiteSpace(_dataDir) ? ProjectSettings.GlobalizePath("res://..") : _dataDir)
			: _telemetryDir;
		_telemetryLogger = new RunTelemetryLogger(logDir, modelName, providerMode)
		{
			PromptSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(DualTrackLLMClient.StaticSingleStreamingSystemPrompt)))
		};
		_engine.TelemetryLogger = _telemetryLogger;
		_narrativeDirector.Reset();
		_healthMonitor.Reset(_broadcastClockSec);
		_lastHealthSucceededCount = _llmScheduler.Client.SucceededRequests;
		_lastHealthFailedCount = _llmScheduler.Client.FailedRequests + _llmScheduler.Client.TimedOutRequests;
		_lastHelipadState = Core.Simulation.World.EvacAircraftState.StandbyRefueling;
		_finaleSfxPlayed = false;

		_worldRenderer.RebuildStaticWorld(_engine);
		_kaijuRenderer?.Reset();
		_camera.ResetView(cfg.MapSizeMeters);

		// 重置 P2 广播级事件总线、自动导播、大字幕与合规破案候选槽位
		_broadcastBus.Reset();
		_autoDirector.Reset();
		_autoDirector.PovFollowMode = _engine.Torch.IsActive;
		_subtitleQueue.Reset();
		_broadcastHud?.Reset();
		_intermissionRecap?.HideOverlay();
		_broadcastClockSec = 0f;
		_commentaryTimerSec = 3.0f;
		_commentaryInFlight = false;
		_lastFocalSpeakerId = -1;
		_directorDesiredYaw = _camera.Yaw;
		_directorDesiredPitch = _camera.Pitch;
		_occlusionRecheckAccum = 0f;
		_celebrationOutroRemainSec = 0f;
		_victoryFinalized = false;
		_autoNextOutroActive = false;
		_autoNextRemainSec = 0f;
		_broadcastSuspectSlots = BroadcastStateBuilder.BuildMysterySuspectSlots(_engine);
		_broadcastHud?.SetNarration(BroadcastStateBuilder.BuildRuleBasedNarration(_engine, Array.Empty<BroadcastEvent>()));

		// 零玩家干预模式：进入时钟冻结的开局三阶段预热 Loading（灾难 + 3步线索 + 首批自适应核心灵魂觉醒后再正式开跑）
		BeginPreloadPhase();
		ApplyBroadcastModeVisibility();
		RefreshHudText();
	}

	private void ApplySelectedLlmTrack(int idx)
	{
		if (_llmPresetOptions.Count == 0)
			_llmPresetOptions = LlmRuntimeOptionResolver.BuildFromCurrentEnvironment();

		int safeIdx = Math.Clamp(idx, 0, _llmPresetOptions.Count - 1);
		var preset = _llmPresetOptions[safeIdx];
		_llmScheduler.Mode = preset.Mode;

		switch (preset.Mode)
		{
			case LLMRunMode.LocalOllama:
				_llmScheduler.Client.UpdateEndpoint(LLMTrack.LocalHighFreq, LLMTrackEndpoint.CreateLocalOllama());
				break;
			case LLMRunMode.CloudApi:
				_llmScheduler.Client.UpdateEndpoint(
					LLMTrack.CloudHighQuality,
					LLMTrackEndpoint.CreateCloudFromEnvironment(modelOverride: preset.CloudModelOverride, timeoutMs: preset.CloudTimeoutMs));
				break;
			default:
				if (_isPreloading)
					FinishPreloadPhase(skipped: false);
				break;
		}
		var (modelName, providerMode) = ResolveTelemetryModelIdentity();
		_telemetryLogger?.UpdateRuntimeModel(modelName, providerMode);
	}

	private (string ModelName, string ProviderMode) ResolveTelemetryModelIdentity()
	{
		if (_llmScheduler == null) return ("unknown", "Local");
		return _llmScheduler.Mode switch
		{
			LLMRunMode.LocalOllama => (_llmScheduler.Client.GetEndpoint(LLMTrack.LocalHighFreq).Model, "Local"),
			LLMRunMode.CloudApi => (_llmScheduler.Client.GetEndpoint(LLMTrack.CloudHighQuality).Model, "Cloud"),
			_ => ("demo-mock", "Mock")
		};
	}

	private void FinalizeTelemetryRun(bool manualAbort)
	{
		if (_engine == null || _telemetryLogger == null) return;
		string title = string.IsNullOrWhiteSpace(_activeDisasterTitle) ? _engine.GetDisasterSummary() : _activeDisasterTitle;
		_telemetryLogger.FinalizeRun(_engine, manualAbort, title);
		if (!string.IsNullOrWhiteSpace(_saveDir))
			_livePkEngine.SaveDetectiveLeaderboard(System.IO.Path.Combine(_saveDir, "DetectiveLeaderboard.json"));

		// 真接线导出高光切片时间戳清单与终局人物故事卡（与 run_*.jsonl 同目录，严格基于真实事件证据）
		try
		{
			var clips = HighlightTagger.TagHighlightsFromJsonl(_telemetryLogger.JsonlPath, _telemetryLogger.RunId);
			string hlPath = System.IO.Path.Combine(_telemetryLogger.LogDirectory, $"highlights_{_telemetryLogger.RunId}.json");
			HighlightTagger.WriteHighlightsJson(hlPath, clips);

			var cards = HighlightTagger.BuildStoryCards(_engine, maxCards: 6);
			string cardsPath = System.IO.Path.Combine(_telemetryLogger.LogDirectory, $"story_cards_{_telemetryLogger.RunId}.json");
			string cardsJson = System.Text.Json.JsonSerializer.Serialize(cards, new System.Text.Json.JsonSerializerOptions
			{
				WriteIndented = true,
				Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
			});
			System.IO.File.WriteAllText(cardsPath, cardsJson, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
		}
		catch (Exception ex)
		{
			GD.PushWarning($"[HighlightTagger] 导出高光/故事卡失败: {ex.Message}");
		}
	}

	private void BeginPreloadPhase()
	{
		_preloadRecentAwakenings.Clear();
		_preloadElapsedSec = 0f;
		_preloadTargetAwakened = _llmScheduler.GetRecommendedPreloadAwakenTarget(_engine.Agents.Count);

		// 离线演示 Mock 无需阻塞等待，直接瞬间进入沙盒
		if (_llmScheduler.Mode == LLMRunMode.DemoMock || _preloadTargetAwakened <= 0)
		{
			_isPreloading = false;
			_llmScheduler.SuppressCrisisEvaluation = false;
			_llmScheduler.HoldPreDisasterClock = false;
			if (_loadingBackdrop != null) _loadingBackdrop.Visible = false;
			var (mockModel, mockProvider) = ResolveTelemetryModelIdentity();
			_telemetryLogger?.BeginRun(_engine, mockModel, mockProvider, _activeDisasterTitle);
			return;
		}

		_isPreloading = true;
		_audioManager?.SetAmbientScene(AmbientSceneKind.City, isLoadingPhase: true);
		// 预热冻结期禁止在 0.0s 市民尚未出门移动前就隔空解开危机阶段，也不提前扣减灾前思考配额与倒计时！
		_llmScheduler.SuppressCrisisEvaluation = true;
		_llmScheduler.HoldPreDisasterClock = true;
		// 预热期间临时解除思考节拍限速，全速完成灾难 + 线索 + 首批种子灵魂觉醒；进场瞬间自动恢复用户所选节拍！
		_llmScheduler.Gate.SetMinRequestInterval(0.0);
		if (_loadingBackdrop != null)
		{
			_loadingBackdrop.Visible = true;
			UpdatePreloadOverlay(0f);
		}
	}

	private void UpdatePreloadOverlay(float dt)
	{
		if (!_isPreloading || _loadingBackdrop == null) return;

		bool disasterReady = _llmScheduler.IsDynamicDisasterReady;
		bool crisisReady = _llmScheduler.IsCrisisPlanReady(_engine);
		int awakened = LLMScheduler.CountAwakenedAgents(_engine);
		int target = Math.Max(1, _preloadTargetAwakened);

		// 达成全部三阶段目标：自动淡出遮罩、恢复思考节拍并正式解冻模拟时钟！
		if (disasterReady && crisisReady && awakened >= target)
		{
			FinishPreloadPhase(skipped: false);
			return;
		}

		// 24h 无人值守防卡死护栏：若云端临时抽风/429 导致预热超时 >= 55s，自动进入沙盒后台异步续唤醒，绝不黑屏死锁直播！
		if (_autoNextRoundEnabled && _isBroadcastMode && _preloadElapsedSec >= PreloadHardTimeoutSec)
		{
			GD.PushWarning($"[MainSandboxController] 预热已达 {PreloadHardTimeoutSec:F0}s 无人值守上限，自动进入沙盒并在后台继续唤醒剩余 AI。");
			FinishPreloadPhase(skipped: true);
			return;
		}

		int dots = ((int)(_preloadElapsedSec * 2.4f) % 3) + 1;
		_lblLoadingTitle.Text = $"⏳ 沙盒世界预热中{new string('.', dots)}";

		string presetName = (_optLlmTrack != null && _optLlmTrack.Selected >= 0 && _optLlmTrack.Selected < _llmPresetOptions.Count)
			? _llmPresetOptions[_optLlmTrack.Selected].DisplayLabel
			: (_llmScheduler.Mode == LLMRunMode.LocalOllama ? "本地大模型" : "云端 API");
		string modeHint = _llmScheduler.Mode == LLMRunMode.CloudApi
			? $"云端自适应预热：全速唤醒首批 {target} 位核心灵魂"
			: $"本地自适应预热：优先唤醒首批 {target} 位持线索核心灵魂";
		_lblLoadingEngine.Text = $"当前大脑：{presetName}  ·  {modeHint}  ·  已耗时 {_preloadElapsedSec:F0}s";

		int planChars = _llmScheduler.CrisisPlanStreamChars;
		double planElapsed = _llmScheduler.CrisisPlanElapsedSec;
		string s1 = disasterReady
			? $"✅ 1/3 灾难确立：【{_activeDisasterTitle}】"
			: "⏳ 1/3 正在构筑本局原创灾难与空间覆盖形态...";
		string s2 = !disasterReady
			? "○ 2/3 等待灾难确立后流式生成隐藏线索蓝图"
			: (crisisReady
				? (_llmScheduler.CrisisPlanFallbackUsed
					? $"✅ 2/3 危机蓝图就绪（超时已切本地灾种兜底）：{_engine.CrisisPlan?.DifficultySpec.TierLabel ?? "多步"} ({_engine.CrisisPlan?.TotalStepCount ?? 3}步) · {_engine.CrisisPlan?.InitialClues.Count ?? 0} 条线索已分发"
					: $"✅ 2/3 危机蓝图就绪（耗时 {planElapsed:F1}s）：{_engine.CrisisPlan?.DifficultySpec.TierLabel ?? "多步"} ({_engine.CrisisPlan?.TotalStepCount ?? 3}步) · {_engine.CrisisPlan?.InitialClues.Count ?? 0} 条线索已秘密分发")
				: $"⏳ 2/3 流式生成隐藏线索蓝图中（已耗时 {planElapsed:F0}s · 已接收 {planChars} 字）...");
		string s3 = (!disasterReady)
			? $"○ 3/3 等待首批核心 AI 灵魂觉醒（目标 {target} / {_engine.Agents.Count} 人）"
			: (!crisisReady
				? $"⚡ 3/3 并行先启唤醒基础灵魂：{awakened} / {target} 人（蓝图就绪后立即优先唤醒核心专家）"
				: $"⏳ 3/3 正在唤醒首批核心 AI 灵魂：{awakened} / {target} 人（剩余 {_engine.Agents.Count - awakened} 人将在开局后持续觉醒）");
		_lblLoadingSteps.Text = $"{s1}\n{s2}\n{s3}";

		float crisisStreamFrac = crisisReady ? 1.0f : (disasterReady ? Math.Clamp(planChars / 900f, 0.08f, 0.92f) : 0f);
		float progress = (disasterReady ? 0.15f : 0.05f)
			+ 0.18f * crisisStreamFrac
			+ 0.67f * Math.Clamp(awakened / (float)target, 0f, 1f);
		_barLoadingProgress.Value = progress * 100f;
		_lblLoadingPercent.Text = $"{progress * 100f:F0}%";

		var liveSb = new System.Text.StringBuilder(256);
		if (_streamingNpcId >= 0 && _streamingNpcId < _engine.Agents.Count)
		{
			var sn = _engine.Agents[_streamingNpcId];
			string piece = !string.IsNullOrWhiteSpace(_streamingSpeech)
				? $"「{_streamingSpeech}▍」"
				: (!string.IsNullOrWhiteSpace(_streamingMonologue) ? $"{_streamingMonologue}▍" : "正在思考开局策略与路线▍");
			liveSb.AppendLine($"⚡ 正在唤醒：{sn.Name}({sn.Occupation}) ▸ {piece}");
		}
		else if (_llmScheduler.Client.FailedRequests > 0 || _llmScheduler.Client.TimedOutRequests > 0)
		{
			liveSb.AppendLine($"⚠️ 引擎连接提示：{_llmScheduler.Client.LastStatus}（请确认本地服务已运行，或点击下方切至离线演示）");
		}
		else
		{
			liveSb.AppendLine("⚡ 模拟时钟已冻结在 T-28.0h（不耗口粮、不扣倒计时），预热完毕立刻开局...");
		}

		for (int i = 0; i < _preloadRecentAwakenings.Count; i++)
			liveSb.AppendLine(_preloadRecentAwakenings[i]);
		_lblLoadingLive.Text = liveSb.ToString().TrimEnd();

		bool canSkipNow = (disasterReady && crisisReady && awakened >= Math.Min(3, target))
			|| _preloadElapsedSec >= 12.0f
			|| _llmScheduler.Client.FailedRequests >= 2;
		_btnSkipLoading.Disabled = !canSkipNow;
		_btnSkipLoading.Text = canSkipNow
			? $"⚡ 立即进入沙盒（已觉醒 {awakened} 人，其余后台继续）"
			: "⏳ 等待灾难、线索与首批核心灵魂就绪后可提前进入...";
	}

	private void FinishPreloadPhase(bool skipped)
	{
		if (!_isPreloading) return;
		_isPreloading = false;
		_audioManager?.SetAmbientScene(ResolveCurrentAmbientScene(), isLoadingPhase: false);
		_llmScheduler.SuppressCrisisEvaluation = false;
		_llmScheduler.HoldPreDisasterClock = false;
		if (_loadingBackdrop != null) _loadingBackdrop.Visible = false;

		// 立即恢复玩家原本选定的思考节拍限速
		if (_optLlmRateLimit != null)
			ApplySelectedLlmRateLimit(_optLlmRateLimit.Selected);

		int awakened = LLMScheduler.CountAwakenedAgents(_engine);
		var (runModel, runProvider) = ResolveTelemetryModelIdentity();
		_telemetryLogger?.BeginRun(_engine, runModel, runProvider, _activeDisasterTitle);
		int stepCount = _engine.CrisisPlan?.TotalStepCount ?? 3;
		string tag = skipped
			? $"🚀 已提前进入沙盒（首批 {awakened}/{_engine.Agents.Count} 位独立灵魂已觉醒，其余市民在后台继续高速觉醒）！"
			: $"🚀 开局预热完成：灾难【{_activeDisasterTitle}】、{stepCount} 步危机蓝图与首批 {awakened} 位核心灵魂全部就位，T-28.0h 正式开始！";
		_engine.PushWorldFeedEvent(WorldFeedKind.Milestone, "salute_rally", tag, -1, 0f, _engine.Layout.UrbanCenterZ);
		if (_engine.Torch.IsActive && _engine.Torch.CurrentBearerNpcId >= 0 && _engine.Torch.CurrentBearerNpcId < _engine.Agents.Count)
		{
			var bearer = _engine.Agents[_engine.Torch.CurrentBearerNpcId];
			var spec = ProtagonistArchetypeSpec.Get(bearer.PovArchetype);
			string archName = spec?.DisplayName ?? "火种主角";
			string traitTag = spec != null ? spec.ShortTag : "独立";
			string goalTag = bearer.Traits.Altruism >= 0.65f ? "救助他人与协同破局" : (bearer.Traits.Altruism <= 0.30f ? "优先屯粮自保" : "审慎应变求生");
			_broadcastHud?.ShowPovOpeningCard(
				Math.Max(1, bearer.TorchGeneration),
				_contentGuard.SanitizeBroadcastText(bearer.Name),
				archName,
				traitTag,
				goalTag,
				_contentGuard.SanitizeBroadcastText(bearer.TorchInheritedFromSummary));
		}
		RefreshHudText();
	}

	private void ApplySelectedLlmRateLimit(int idx)
	{
		double intervalSec = idx switch
		{
			1 => 2.5,
			2 => _llmScheduler != null ? Math.Clamp(_llmScheduler.LiveThoughtIntervalSec, 1.0, 60.0) : 5.0,
			3 => 8.0,
			4 => 12.0,
			_ => 0.0
		};
		// 在线快模型即使选“不限速”，灾前也保底 1.5s 最低物理机动窗口（避免车还没动倒计时连跳 2h）
		if (idx == 0 && _llmScheduler != null && _llmScheduler.Mode == LLMRunMode.CloudApi)
			intervalSec = 1.5;
		if (_llmScheduler != null)
		{
			_llmScheduler.BaseMinRequestIntervalSec = intervalSec;
			_llmScheduler.Gate.SetMinRequestInterval(intervalSec);
		}
	}

	private void HandleGroundClick(Vector3 worldPos)
	{
		// 1. 优先检测是否点击了 3D 地图上的存世文明遗物废墟信标（14m 内）
		CivilizationRelic? bestRelic = null;
		float bestRelicD2 = 14f * 14f;
		var relics = _engine.ActiveWorldRelics;
		for (int i = 0; i < relics.Count; i++)
		{
			var r = relics[i];
			if (r.IsCatalogedInArchive) continue;
			float dx = r.X - worldPos.X;
			float dz = r.Z - worldPos.Z;
			float d2 = dx * dx + dz * dz;
			if (d2 < bestRelicD2)
			{
				bestRelicD2 = d2;
				bestRelic = r;
			}
		}

		int bestId = -1;
		float bestD2 = 400f; // 20m 拾取半径
		var agents = _engine.Agents;
		for (int i = 0; i < agents.Count; i++)
		{
			float dx = agents[i].X - worldPos.X;
			float dz = agents[i].Z - worldPos.Z;
			float d2 = dx * dx + dz * dz;
			if (d2 < bestD2)
			{
				bestD2 = d2;
				bestId = i;
			}
		}

		if (bestRelic != null && bestRelicD2 <= bestD2)
		{
			_inspectedRelic = bestRelic;
			string body = bestRelic.IsReadable
				? $"「{bestRelic.RenderedMessage}」"
				: $"【无字残骸】{bestRelic.DestructionNote}";
			string banner = $"🏺 第{bestRelic.OriginGeneration}世遗物 [{bestRelic.GetCarrierLabel()}·完整度{bestRelic.Integrity * 100f:F0}%] 作者:{bestRelic.AuthorRole}{bestRelic.AuthorName} — {body}";
			if (_lblStreamThinkingBar != null) _lblStreamThinkingBar.Text = banner;
			_newsQueue.Enqueue(new NewsAlertEvent(NewsAlertSeverity.Info, banner, bestRelic.X, bestRelic.Z));
			RefreshHudText();
			return;
		}

		if (bestId >= 0)
		{
			_inspectedRelic = null;
			FocusNpcById(bestId, zoomDistance: Mathf.Min(_camera.Distance, MiniatureBattlefieldConfig.CloseupZoomMeters));
		}
	}

	private void BuildOverlayHud()
	{
		var canvas = new CanvasLayer { Name = "SandboxHUD" };
		AddChild(canvas);

		// 底层先挂载 15 槽位屏幕空间喊话气泡对象池（保证永远位于 HUD 面板下方且不拦截点击）
		_bubblePool = new SpeechBubblePool { Name = "SpeechBubblePool" };
		canvas.AddChild(_bubblePool);
		_thoughtBubblePool = new ThoughtBubblePool { Name = "ThoughtBubblePool", Visible = _isBroadcastMode };
		canvas.AddChild(_thoughtBubblePool);

		// 统一 Deep Slate Tactical Glass 专业主题系统（彻底替换原生生硬灰框，统一圆角/悬浮态/细滚动条/对比度）
		var hudTheme = BuildProHudTheme();

		// 全屏声明式弹性布局根节点（透明区 MouseFilter=Ignore，完整透传鼠标拖拽与 3D 拾取，数学上 100% 杜绝任何面板重叠！）
		var hudRoot = new Control
		{
			Name = "HudRoot",
			Theme = hudTheme,
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_researchHudRoot = hudRoot;
		canvas.AddChild(hudRoot);

		var rootMargin = new MarginContainer
		{
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		rootMargin.AddThemeConstantOverride("margin_left", 10);
		rootMargin.AddThemeConstantOverride("margin_right", 10);
		rootMargin.AddThemeConstantOverride("margin_top", 8);
		rootMargin.AddThemeConstantOverride("margin_bottom", 10);
		hudRoot.AddChild(rootMargin);

		var outerVBox = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		outerVBox.AddThemeConstantOverride("separation", 8);
		rootMargin.AddChild(outerVBox);

		// ==================== 1. 顶部通栏指挥条（全宽自适应，左信息胶囊 + 右操作组，绝不溢出遮挡） ====================
		var topBar = CreateGlassPanel(hudTheme, alpha: 0.90f, padX: 10, padY: 6, radius: 10);
		topBar.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		outerVBox.AddChild(topBar);

		var topRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		topRow.AddThemeConstantOverride("separation", 6);
		topBar.AddChild(topRow);

		// 左段：轮次与灾变主徽章（弹性占满剩余空间，过长自动省略且悬停显示全文，永不挤出右侧按钮）
		var disasterPill = CreateBadgeContainer(new Color(0.11f, 0.17f, 0.29f, 0.92f), new Color(0.28f, 0.68f, 0.96f, 0.42f));
		disasterPill.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		topRow.AddChild(disasterPill);

		_lblTopDisaster = new Label
		{
			Text = "初始化中...",
			ClipText = true,
			TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			MouseFilter = Control.MouseFilterEnum.Pass
		};
		_lblTopDisaster.AddThemeFontSizeOverride("font_size", 13);
		_lblTopDisaster.AddThemeColorOverride("font_color", new Color(0.94f, 0.97f, 1.0f));
		disasterPill.AddChild(_lblTopDisaster);

		// 倒计时高对比语义微胶囊
		var timerPill = CreateBadgeContainer(new Color(0.18f, 0.13f, 0.08f, 0.92f), new Color(0.98f, 0.72f, 0.26f, 0.55f));
		topRow.AddChild(timerPill);
		_lblTopTimer = new Label { Text = "T-28.0h" };
		_lblTopTimer.AddThemeFontSizeOverride("font_size", 13);
		_lblTopTimer.AddThemeColorOverride("font_color", new Color(1.0f, 0.86f, 0.48f));
		timerPill.AddChild(_lblTopTimer);

		// 核心生存指标胶囊
		var metricPill = CreateBadgeContainer(new Color(0.08f, 0.17f, 0.16f, 0.90f), new Color(0.24f, 0.82f, 0.66f, 0.45f));
		topRow.AddChild(metricPill);
		_lblTopMetrics = new Label { Text = "存活 50/50 · 觉醒 0" };
		_lblTopMetrics.AddThemeFontSizeOverride("font_size", 12);
		_lblTopMetrics.AddThemeColorOverride("font_color", new Color(0.66f, 0.96f, 0.84f));
		metricPill.AddChild(_lblTopMetrics);

		topRow.AddChild(new VSeparator());

		// 播放与缩放组
		_btnPause = CreateCompactButton("⏸ 暂停", 12);
		_btnPause.Pressed += () =>
		{
			_paused = !_paused;
			_btnPause.Text = _paused ? "▶ 继续" : "⏸ 暂停";
		};
		topRow.AddChild(_btnPause);

		_btnSpeed = CreateCompactButton("1x", 12);
		_btnSpeed.Pressed += () =>
		{
			_speedMultiplier = _speedMultiplier < 0.4f ? 0.5f
				: (_speedMultiplier < 0.8f ? 1f
				: (_speedMultiplier < 1.5f ? 2f
				: (_speedMultiplier < 4f ? 5f
				: (_speedMultiplier < 10f ? 12f : 0.25f))));
			_btnSpeed.Text = _speedMultiplier < 1f ? $"{_speedMultiplier:0.##}x" : $"{_speedMultiplier:0}x";
		};
		topRow.AddChild(_btnSpeed);

		var btnRestart = CreateCompactButton("🔄 新局", 12);
		btnRestart.Pressed += () => StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
		topRow.AddChild(btnRestart);

		_btnUiScale = CreateCompactButton("A 标准", 12);
		_btnUiScale.TooltipText = "切换界面缩放倍率（1.0x / 1.25x / 1.5x）";
		_btnUiScale.Pressed += () =>
		{
			_uiScaleFactor = _uiScaleFactor < 1.1f ? 1.25f : (_uiScaleFactor < 1.4f ? 1.5f : 1.0f);
			GetWindow().ContentScaleFactor = _uiScaleFactor;
			_btnUiScale.Text = _uiScaleFactor < 1.1f ? "A 标准" : (_uiScaleFactor < 1.4f ? "A 大" : "A 特大");
			SyncLeftDrawerHeight();
		};
		topRow.AddChild(_btnUiScale);

		topRow.AddChild(new VSeparator());

		// 深度观察弹窗入口组
		_btnOpenLibrary = CreateCompactButton($"📚 资料馆({_archiveLibrary.Count})", 12, new Color(0.56f, 0.88f, 1.0f));
		_btnOpenLibrary.Pressed += OpenArchiveLibraryViewer;
		topRow.AddChild(_btnOpenLibrary);

		_btnOpenEvolution = CreateCompactButton($"🧬 演化({_lineageStore.CompletedGenerations}轮)", 12, new Color(0.56f, 0.96f, 0.74f));
		_btnOpenEvolution.Pressed += OpenEvolutionViewer;
		topRow.AddChild(_btnOpenEvolution);

		_btnOpenCrisis = CreateCompactButton("🧩 线索(0/3)", 12, new Color(1.0f, 0.84f, 0.44f));
		_btnOpenCrisis.Pressed += OpenCrisisViewer;
		topRow.AddChild(_btnOpenCrisis);

		_btnShowEndgame = CreateCompactButton("📊 总结", 12, new Color(1.0f, 0.88f, 0.40f));
		_btnShowEndgame.Visible = false;
		_btnShowEndgame.Pressed += OpenEndgameSummary;
		topRow.AddChild(_btnShowEndgame);

		topRow.AddChild(new VSeparator());

		// 两侧抽屉一键隐藏/呼出开关（想纯享 100% 全屏 3D 城景时一键清空两侧！）
		_btnToggleLeftDrawer = CreateCompactButton("⚙ 设定", 12, new Color(0.68f, 0.86f, 1.0f));
		_btnToggleLeftDrawer.TooltipText = "展开 / 隐藏左侧实验设定抽屉";
		_btnToggleLeftDrawer.Pressed += () =>
		{
			_leftDrawerPanel.Visible = !_leftDrawerPanel.Visible;
			UpdateDrawerToggleStyle(_btnToggleLeftDrawer, _leftDrawerPanel.Visible);
		};
		topRow.AddChild(_btnToggleLeftDrawer);

		_btnToggleRightDrawer = CreateCompactButton("👤 透视", 12, new Color(0.68f, 0.86f, 1.0f));
		_btnToggleRightDrawer.TooltipText = "展开 / 隐藏右侧 KOL 与 NPC 透视抽屉";
		_btnToggleRightDrawer.Pressed += () =>
		{
			_rightDrawerPanel.Visible = !_rightDrawerPanel.Visible;
			UpdateDrawerToggleStyle(_btnToggleRightDrawer, _rightDrawerPanel.Visible);
		};
		topRow.AddChild(_btnToggleRightDrawer);

		var btnEnterBroadcast = CreateCompactButton("🎬 F2观演", 12, new Color(1.0f, 0.82f, 0.36f));
		btnEnterBroadcast.TooltipText = "切换至 16:9 纯净观演模式（快捷键 F2）";
		btnEnterBroadcast.Pressed += ToggleBroadcastMode;
		topRow.AddChild(btnEnterBroadcast);

		// 仅在非演出科研设置界面提供退出按钮（防误触二次确认，支持退出全屏或关闭游戏）
		var btnExitApp = CreateCompactButton("退出", 12, new Color(1.0f, 0.72f, 0.72f));
		btnExitApp.TooltipText = "退出全屏或关闭游戏（需二次确认）";
		ApplyDangerButtonStyle(btnExitApp, solid: false);
		btnExitApp.Pressed += OpenExitConfirmDialog;
		topRow.AddChild(btnExitApp);

		// ==================== 2. 中间自适应三栏工作区（数学上 100% 永不重叠！） ====================
		var workspaceRow = new HBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		workspaceRow.AddThemeConstantOverride("separation", 10);
		outerVBox.AddChild(workspaceRow);

		// ---------- 2A. 左侧设定与全城总览抽屉（贴内容自适应高度，超屏自动滚轮） ----------
		_leftDrawerPanel = CreateGlassPanel(hudTheme, alpha: 0.86f, padX: 8, padY: 8, radius: 10);
		_leftDrawerPanel.CustomMinimumSize = new Vector2(256f, 0f);
		_leftDrawerPanel.SizeFlagsVertical = Control.SizeFlags.ShrinkBegin;
		_leftDrawerPanel.ClipContents = true;
		workspaceRow.AddChild(_leftDrawerPanel);

		var leftRoot = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		leftRoot.AddThemeConstantOverride("separation", 6);
		_leftDrawerPanel.AddChild(leftRoot);

		var leftHeader = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		var lblLeftTitle = new Label
		{
			Text = "⚙ 实验与大脑设定",
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lblLeftTitle.AddThemeFontSizeOverride("font_size", 13);
		lblLeftTitle.AddThemeColorOverride("font_color", new Color(0.92f, 0.96f, 1.0f));
		leftHeader.AddChild(lblLeftTitle);

		var btnHideLeft = CreateCompactButton("×", 12, new Color(0.68f, 0.76f, 0.88f));
		btnHideLeft.TooltipText = "收起设定抽屉（可从顶部 ⚙设定 重新打开）";
		btnHideLeft.Pressed += () =>
		{
			_leftDrawerPanel.Visible = false;
			UpdateDrawerToggleStyle(_btnToggleLeftDrawer, false);
		};
		leftHeader.AddChild(btnHideLeft);
		leftRoot.AddChild(leftHeader);

		_leftDrawerScroll = new ScrollContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		leftRoot.AddChild(_leftDrawerScroll);

		_leftDrawerContent = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_leftDrawerContent.AddThemeConstantOverride("separation", 8);
		_leftDrawerScroll.AddChild(_leftDrawerContent);

		// 分组卡片 1：灾变与人口设定
		var cardExperiment = CreateSubCard(_leftDrawerContent, "灾难与社区参数");
		_optDisaster = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optDisaster.AddThemeFontSizeOverride("font_size", 12);
		_optDisaster.AddItem("🤖 AI 无限原创灾难（每局新类型+覆盖）");
		_optDisaster.AddItem("🌪️ 多维随机池（14+原型×7覆盖）");
		_optDisaster.AddItem("经典: 城市特大火灾");
		_optDisaster.AddItem("经典: 未知致命瘟疫");
		_optDisaster.AddItem("经典: 僵尸潮爆发");
		_optDisaster.AddItem("经典: 外星人入侵");
		_optDisaster.AddItem("经典: 战争城区轰炸");
		_optDisaster.AddItem("经典复合: 火灾 + 瘟疫");
		_optDisaster.AddItem("怪兽入侵（全谱系随机）");
		_optDisaster.AddItem("怪兽: 深海核能巨蜥 (50m)");
		_optDisaster.AddItem("怪兽: 泰坦巨猿 (42m)");
		_optDisaster.AddItem("怪兽: 灾厄翼皇 (翼展62m)");
		_optDisaster.AddItem("怪兽: 深渊触手兽 (46m)");
		_optDisaster.AddItem("怪兽: 深渊母巢兽 (35m)");
		_optDisaster.AddItem("怪兽: Ⅳ级双兽海空夹击（巨蜥+翼皇）");
		_optDisaster.AddItem("🌲 自然灾害（随机池 · 无怪兽）");
		_optDisaster.AddItem("☢️ 其他灾害（瘟疫/丧尸/核战/外星/工业）");
		_optDisaster.AddItem("🛡️ 直播安全包（无核战/丧尸/瘟疫）");
		_optDisaster.Selected = ResolveDisasterDropdownIndexFromEnv();
		_envDisasterTypeKey = System.Environment.GetEnvironmentVariable("DISASTER_TYPE")?.Trim() ?? string.Empty;
		cardExperiment.AddChild(_optDisaster);

		_optIntensity = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optIntensity.AddThemeFontSizeOverride("font_size", 12);
		_optIntensity.AddItem("🌋 灾难烈度: 高危末日（仅 Ⅲ~Ⅳ 级 · 默认）");
		_optIntensity.AddItem("🌋 灾难烈度: 灭世深渊（固定 Ⅳ 级）");
		_optIntensity.AddItem("🌋 灾难烈度: 标准演化（Ⅱ~Ⅳ 级，无 Ⅰ 级）");
		_optIntensity.AddItem("🌋 灾难烈度: 全谱随机（Ⅰ~Ⅳ 级）");
		_optIntensity.Selected = ResolveIntensityDropdownIndexFromEnv();
		cardExperiment.AddChild(_optIntensity);

		_optScale = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optScale.AddThemeFontSizeOverride("font_size", 12);
		_optScale.AddItem("24位独立AI (默认·极速轮询)");
		_optScale.AddItem("40位独立AI (均衡轮询)");
		_optScale.AddItem("50位独立AI (完整小镇)");
		_customEnvPopulation = ResolvePopulationCountFromEnv();
		if (_customEnvPopulation is int envPop)
		{
			if (envPop == 24)
				_optScale.Selected = 0;
			else if (envPop == 40)
				_optScale.Selected = 1;
			else if (envPop == 50)
				_optScale.Selected = 2;
			else
			{
				_optScale.AddItem($"{envPop}位独立AI (bat自定义)");
				_optScale.Selected = 3;
			}
		}
		else
		{
			_optScale.Selected = 0;
		}
		cardExperiment.AddChild(_optScale);

		var btnToggleAdv = CreateCompactButton("▸ 高级与观测参数", 11, new Color(0.68f, 0.80f, 0.94f));
		btnToggleAdv.Alignment = HorizontalAlignment.Left;
		cardExperiment.AddChild(btnToggleAdv);
		_advancedExperimentBox = new VBoxContainer
		{
			Visible = false,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_advancedExperimentBox.AddThemeConstantOverride("separation", 6);
		cardExperiment.AddChild(_advancedExperimentBox);
		btnToggleAdv.Pressed += () =>
		{
			if (_advancedExperimentBox == null) return;
			_advancedExperimentBox.Visible = !_advancedExperimentBox.Visible;
			btnToggleAdv.Text = _advancedExperimentBox.Visible ? "▾ 收起高级参数" : "▸ 高级与观测参数";
			SyncLeftDrawerHeight();
		};

		_optMaxKols = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optMaxKols.AddThemeFontSizeOverride("font_size", 12);
		_optMaxKols.AddItem("KOL 上限: 3人");
		_optMaxKols.AddItem("KOL 上限: 5人 (默认)");
		_optMaxKols.AddItem("KOL 上限: 8人");
		_optMaxKols.AddItem("KOL 上限: 12人");
		_optMaxKols.Selected = 1;
		_advancedExperimentBox.AddChild(_optMaxKols);

		_optSaboteurMode = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optSaboteurMode.AddThemeFontSizeOverride("font_size", 12);
		_optSaboteurMode.AddItem("🕵️ 暗流破坏者: 关闭（纯净协作）");
		_optSaboteurMode.AddItem("🕵️ 暗流破坏者: 随机 1~2 名");
		_optSaboteurMode.AddItem("🕵️ 暗流破坏者: 固定 2 名");
		_optSaboteurMode.Selected = ResolveSaboteurModeIndexFromEnv();
		cardExperiment.AddChild(_optSaboteurMode);

		_optPovArchetype = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optPovArchetype.AddThemeFontSizeOverride("font_size", 12);
		_optPovArchetype.AddItem("POV 主角: 关闭（纯群像）");
		_optPovArchetype.AddItem("POV 主角: 每局随机原型");
		_optPovArchetype.AddItem("#角1 逆行急救员");
		_optPovArchetype.AddItem("#角2 实用派总工");
		_optPovArchetype.AddItem("#角3 精明囤粮客");
		_optPovArchetype.AddItem("#角4 多疑吹哨人");
		_optPovArchetype.AddItem("#角5 退伍老街坊");
		_optPovArchetype.AddItem("#角6 热血愣头青");
		_optPovArchetype.Selected = ResolvePovArchetypeDropdownIndexFromEnv();
		cardExperiment.AddChild(_optPovArchetype);

		_chkObserverRevealSaboteur = new CheckBox
		{
			Text = "👁️ 观察者透视身份（剧透）",
			ButtonPressed = ResolveSaboteurRevealFromEnv(),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_chkObserverRevealSaboteur.AddThemeFontSizeOverride("font_size", 11);
		_chkObserverRevealSaboteur.AddThemeColorOverride("font_color", new Color(0.95f, 0.72f, 0.72f));
		_chkObserverRevealSaboteur.Toggled += _ =>
		{
			RefreshHudText();
			SyncLeftDrawerHeight();
		};
		cardExperiment.AddChild(_chkObserverRevealSaboteur);

		_chkIdlePerformance = new CheckBox
		{
			Text = "🎭 空档微动作表演（纯视觉零改逻辑）",
			ButtonPressed = true,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_chkIdlePerformance.AddThemeFontSizeOverride("font_size", 11);
		_chkIdlePerformance.AddThemeColorOverride("font_color", new Color(0.76f, 0.90f, 1.0f));
		_chkIdlePerformance.Toggled += on =>
		{
			if (_engine != null)
				_engine.Config.EnableIdlePerformance = on;
		};
		cardExperiment.AddChild(_chkIdlePerformance);

		// 剧透一键直达名单（默认完全隐藏，仅勾选“观察者透视身份”后展开，点击按钮立刻选中并拉镜头跟拍内奸！）
		_saboteurRevealBox = new VBoxContainer
		{
			Visible = false,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_saboteurRevealBox.AddThemeConstantOverride("separation", 3);
		cardExperiment.AddChild(_saboteurRevealBox);

		_lblSaboteurRevealHint = new Label
		{
			Text = "当前局无内奸（请先选模式并点“应用配置并开新局”）",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblSaboteurRevealHint.AddThemeFontSizeOverride("font_size", 11);
		_lblSaboteurRevealHint.AddThemeColorOverride("font_color", new Color(0.95f, 0.72f, 0.56f));
		_saboteurRevealBox.AddChild(_lblSaboteurRevealHint);

		for (int si = 0; si < MaxSaboteurUiSlots; si++)
		{
			int slotIdx = si;
			_saboteurRevealNpcIds[slotIdx] = -1;
			var sBtn = CreateCompactButton(string.Empty, 11, new Color(1.0f, 0.56f, 0.62f));
			sBtn.Visible = false;
			sBtn.Alignment = HorizontalAlignment.Left;
			sBtn.ClipText = true;
			sBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
			sBtn.CustomMinimumSize = new Vector2(0, 24);
			sBtn.TooltipText = "点击立刻选中该隐藏破坏者并拉镜头跟拍";
			sBtn.Pressed += () =>
			{
				if (_saboteurRevealNpcIds[slotIdx] >= 0)
					FocusNpcById(_saboteurRevealNpcIds[slotIdx], zoomDistance: 52f);
			};
			_saboteurRevealButtons[slotIdx] = sBtn;
			_saboteurRevealBox.AddChild(sBtn);
		}

		// 全界面唯一高对比主 CTA 按钮
		var btnApply = new Button
		{
			Text = "应用配置并开新局",
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			CustomMinimumSize = new Vector2(0, 30)
		};
		btnApply.AddThemeFontSizeOverride("font_size", 12);
		ApplyPrimaryCtaStyle(btnApply);
		btnApply.Pressed += () => StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
		cardExperiment.AddChild(btnApply);

		var lblObserverRule = new Label
		{
			Text = "🔒 零干预：单干、抱团、推举KOL或互斗全由AI自主推理。",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lblObserverRule.AddThemeFontSizeOverride("font_size", 11);
		lblObserverRule.AddThemeColorOverride("font_color", new Color(0.62f, 0.84f, 0.72f));
		cardExperiment.AddChild(lblObserverRule);

		// 分组卡片 2：AI 决策大脑（严格按当前启动 .bat 环境变量动态列出可用模型，绝不塞入未配置的 Gemini 或其他模型！）
		var cardBrain = CreateSubCard(_leftDrawerContent, "AI 决策大脑");
		_llmPresetOptions = LlmRuntimeOptionResolver.BuildFromCurrentEnvironment();
		_optLlmTrack = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optLlmTrack.AddThemeFontSizeOverride("font_size", 12);
		for (int pIdx = 0; pIdx < _llmPresetOptions.Count; pIdx++)
			_optLlmTrack.AddItem(_llmPresetOptions[pIdx].DisplayLabel);

		_optLlmTrack.Selected = 0;
		_optLlmTrack.ItemSelected += idx =>
		{
			int selIdx = (int)idx;
			ApplySelectedLlmTrack(selIdx);
			if (!_userSetRateLimitManually && _optLlmRateLimit != null && selIdx >= 0 && selIdx < _llmPresetOptions.Count)
			{
				// 云端在线 API 响应极快，默认自动切至直播观演节奏（默认 5.0s/次，约 10~12.5 分钟灾前）；本地慢模型默认不限速
				int autoRateIdx = _llmPresetOptions[selIdx].Mode == LLMRunMode.CloudApi ? 2 : 0;
				_optLlmRateLimit.Selected = autoRateIdx;
				if (!_isPreloading) ApplySelectedLlmRateLimit(autoRateIdx);
			}
			RefreshHudText();
		};
		cardBrain.AddChild(_optLlmTrack);

		// AI 思考节拍限速下拉框（实时生效，专治在线云端 API 响应太快 3 分钟速通/烧额度）
		_optLlmRateLimit = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optLlmRateLimit.AddThemeFontSizeOverride("font_size", 12);
		_optLlmRateLimit.AddItem("⚡ 思考节拍: 不限速 (科研速测/本地推荐)");
		_optLlmRateLimit.AddItem("🎯 思考节拍: 每 2.5s 一次 (快节奏在线)");
		_optLlmRateLimit.AddItem($"📺 思考节拍: 每 {_llmScheduler.LiveThoughtIntervalSec:0.#}s 一次 (直播观演推荐)");
		_optLlmRateLimit.AddItem("🐢 思考节拍: 每 8.0s 一次 (慢镜精读)");
		_optLlmRateLimit.AddItem("🧊 思考节拍: 每 12.0s 一次 (极省模式)");
		bool defaultIsCloud = _llmPresetOptions.Count > 0 && _llmPresetOptions[0].Mode == LLMRunMode.CloudApi;
		int defaultRateIdx = _llmScheduler.Gate.MinRequestIntervalSeconds switch
		{
			>= 10.0 => 4,
			>= 6.5  => 3,
			>= 4.0  => 2,
			>= 1.0  => 1,
			_       => (defaultIsCloud ? 2 : 0)
		};
		_optLlmRateLimit.Selected = defaultRateIdx;
		ApplySelectedLlmRateLimit(defaultRateIdx);
		_optLlmRateLimit.ItemSelected += idx =>
		{
			_userSetRateLimitManually = true;
			if (!_isPreloading) ApplySelectedLlmRateLimit((int)idx);
			RefreshHudText();
		};
		cardBrain.AddChild(_optLlmRateLimit);

		_lblLlmStats = new Label
		{
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblLlmStats.AddThemeFontSizeOverride("font_size", 11);
		_lblLlmStats.AddThemeColorOverride("font_color", new Color(0.62f, 0.86f, 1.0f));
		cardBrain.AddChild(_lblLlmStats);

		var lblPureTextNote = new Label
		{
			Text = "⚡ 纯文本高速流式（已关闭视口截屏，显存 100% 用于 AI 独立思考）",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lblPureTextNote.AddThemeFontSizeOverride("font_size", 11);
		lblPureTextNote.AddThemeColorOverride("font_color", new Color(0.58f, 0.82f, 0.72f));
		cardBrain.AddChild(lblPureTextNote);

		// 分组卡片 3：KOL 共决榜（从右侧迁移至左侧底部，均衡左右双栏高度并让右侧专注单人深度透视）
		var kolCard = CreateSubCard(_leftDrawerContent, title: null);
		var kolHeaderRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		kolHeaderRow.AddThemeConstantOverride("separation", 4);
		_lblKolHeader = new Label
		{
			Text = "👑 KOL 共决榜",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblKolHeader.AddThemeFontSizeOverride("font_size", 12);
		_lblKolHeader.AddThemeColorOverride("font_color", new Color(0.98f, 0.86f, 0.48f));
		kolHeaderRow.AddChild(_lblKolHeader);

		var btnFocusLeader = CreateCompactButton("👑 聚焦", 11, new Color(1.0f, 0.88f, 0.52f));
		btnFocusLeader.TooltipText = "镜头聚焦至当前影响力最高的 KOL";
		btnFocusLeader.Pressed += () =>
		{
			var topKols = KolSystem.GetTopKols(_engine.Agents, maxCount: 1);
			var target = topKols.Count > 0
				? topKols[0]
				: _engine.Agents.FirstOrDefault(a => a.IsAlive && a.Role == AgentRole.CommunityLeader);
			if (target != null)
				FocusNpcById(target.Id, zoomDistance: 58f);
		};
		kolHeaderRow.AddChild(btnFocusLeader);
		kolCard.AddChild(kolHeaderRow);

		_lblKolEmptyHint = new Label
		{
			Text = "尚无正式 KOL（市民正自由交互推举或单打独斗）",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblKolEmptyHint.AddThemeFontSizeOverride("font_size", 11);
		_lblKolEmptyHint.AddThemeColorOverride("font_color", new Color(0.58f, 0.68f, 0.82f));
		kolCard.AddChild(_lblKolEmptyHint);

		_kolScroll = new ScrollContainer
		{
			Visible = false,
			CustomMinimumSize = new Vector2(0, 88),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		kolCard.AddChild(_kolScroll);

		var kolListBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		kolListBox.AddThemeConstantOverride("separation", 3);
		_kolScroll.AddChild(kolListBox);

		for (int i = 0; i < _kolRankButtons.Length; i++)
		{
			int slotIndex = i;
			_kolRankNpcIds[slotIndex] = -1;
			var btn = CreateCompactButton(string.Empty, 12);
			btn.Visible = false;
			btn.Alignment = HorizontalAlignment.Left;
			btn.ClipText = true;
			btn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
			btn.CustomMinimumSize = new Vector2(0, 24);
			btn.Pressed += () => FocusNpcById(_kolRankNpcIds[slotIndex]);
			_kolRankButtons[slotIndex] = btn;
			kolListBox.AddChild(btn);
		}

		// ---------- 2B. 中央安全自由 3D 视窗列（顶部嵌快讯横幅 + 中间全透明透传 + 底部嵌动态广场，永不撞左右抽屉！） ----------
		var centerColumn = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		centerColumn.AddThemeConstantOverride("separation", 8);
		workspaceRow.AddChild(centerColumn);

		// 快讯横幅置于中央列顶部，宽度受中央列自动约束，绝不覆盖左右抽屉！
		BuildNewsBanner(centerColumn, hudTheme);

		// 中间完全透明留白，把 3D 视野与所有鼠标手势 100% 交给地图！
		centerColumn.AddChild(new Control
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			MouseFilter = Control.MouseFilterEnum.Ignore
		});

		// 底部全城实时互动与流式思考广场：自动夹在左右抽屉之间动态伸缩，零重叠！
		BuildLiveChatFeed(centerColumn, hudTheme);

		// ---------- 2C. 右侧单人深度透视抽屉（272px 专注个人档案，与左侧 256px 视觉均衡） ----------
		_rightDrawerPanel = CreateGlassPanel(hudTheme, alpha: 0.88f, padX: 8, padY: 8, radius: 10);
		_rightDrawerPanel.CustomMinimumSize = new Vector2(272f, 0f);
		_rightDrawerPanel.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
		_rightDrawerPanel.ClipContents = true;
		workspaceRow.AddChild(_rightDrawerPanel);

		var rightBox = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		rightBox.AddThemeConstantOverride("separation", 6);
		_rightDrawerPanel.AddChild(rightBox);

		var focusRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		focusRow.AddThemeConstantOverride("separation", 4);
		var lblRightTitle = new Label
		{
			Text = "👤 市民深度透视",
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lblRightTitle.AddThemeFontSizeOverride("font_size", 13);
		lblRightTitle.AddThemeColorOverride("font_color", new Color(0.92f, 0.96f, 1.0f));
		focusRow.AddChild(lblRightTitle);

		var btnRandNpc = CreateCompactButton("🎲 随机NPC", 12);
		btnRandNpc.Pressed += () =>
		{
			var alive = _engine.Agents.Where(a => a.IsAlive).ToList();
			if (alive.Count > 0)
			{
				int randId = alive[Random.Shared.Next(alive.Count)].Id;
				FocusNpcById(randId, zoomDistance: 40f);
			}
		};
		focusRow.AddChild(btnRandNpc);

		var btnHideRight = CreateCompactButton("×", 12, new Color(0.68f, 0.76f, 0.88f));
		btnHideRight.TooltipText = "收起右侧透视抽屉（可从顶部 👤透视 重新打开）";
		btnHideRight.Pressed += () =>
		{
			_rightDrawerPanel.Visible = false;
			UpdateDrawerToggleStyle(_btnToggleRightDrawer, false);
		};
		focusRow.AddChild(btnHideRight);
		rightBox.AddChild(focusRow);

		// 右侧卡片：NPC 身份、3 维直观彩色状态条 + 分色语义详情（占满全栏高度，自身丝滑滚轮无嵌套冲突！）
		var npcCard = CreateSubCard(rightBox, title: null, expandVertical: true);

		_lblNpcHeader = new Label
		{
			Text = "点击任意市民透视",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblNpcHeader.AddThemeFontSizeOverride("font_size", 14);
		_lblNpcHeader.AddThemeColorOverride("font_color", new Color(0.95f, 0.98f, 1.0f));
		npcCard.AddChild(_lblNpcHeader);

		_lblNpcSubHeader = new Label
		{
			Text = "城区 · 独立求生",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblNpcSubHeader.AddThemeFontSizeOverride("font_size", 11);
		_lblNpcSubHeader.AddThemeColorOverride("font_color", new Color(0.64f, 0.78f, 0.92f));
		npcCard.AddChild(_lblNpcSubHeader);

		// 生命 / 口粮 / 恐慌 三条紧凑彩色进度微条
		var metersBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		metersBox.AddThemeConstantOverride("separation", 3);
		(_barNpcHp, _lblNpcHpVal) = BuildStatMeter(metersBox, "生命", new Color(0.22f, 0.84f, 0.56f));
		(_barNpcFood, _lblNpcFoodVal) = BuildStatMeter(metersBox, "口粮", new Color(0.96f, 0.76f, 0.24f));
		(_barNpcPanic, _lblNpcPanicVal) = BuildStatMeter(metersBox, "恐慌", new Color(0.96f, 0.42f, 0.42f));
		npcCard.AddChild(metersBox);

		npcCard.AddChild(new HSeparator());

		_rtNpcDetail = new RichTextLabel
		{
			BbcodeEnabled = true,
			ScrollActive = true,
			FitContent = false,
			SelectionEnabled = true,
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		_rtNpcDetail.AddThemeFontSizeOverride("normal_font_size", 12);
		_rtNpcDetail.AddThemeColorOverride("default_color", new Color(0.86f, 0.91f, 0.96f));
		npcCard.AddChild(_rtNpcDetail);

		UpdateDrawerToggleStyle(_btnToggleLeftDrawer, true);
		UpdateDrawerToggleStyle(_btnToggleRightDrawer, true);

		// 构建 P2 16:9 纯净观演 HUD（置于弹窗层下方，默认启用，支持 F2 无缝切换与一键恢复导播）
		_broadcastHud = new BroadcastHudController(canvas, hudTheme, ToggleBroadcastMode, () => _autoDirector.ResumeImmediately(), npcId =>
		{
			if (_engine == null || npcId < 0 || npcId >= _engine.Agents.Count) return;
			_selectedNpcId = npcId;
			var target = _engine.Agents[npcId];
			_followSelectedNpc = true;
			_autoDirector.ResumeImmediately();
			_autoDirector.TriggerPriorityEventShot(new BroadcastEvent(
				BroadcastEventTier.A_Drama, 95, "avatar_click", $"特写 · {target.Name}", npcId, target.X, target.Z, true, _broadcastClockSec));
			_llmScheduler.Gate.Enqueue(npcId, TriggerPriority.P0_PlayerSelected, "观众点击头像聚焦特写", _broadcastClockSec, bypassCooldown: true);
			RefreshHudText();
		},
		onCancelAutoNext: () =>
		{
			_autoNextOutroActive = false;
			_autoNextRoundEnabled = false;
			_intermissionRecap?.HideOverlay();
			OpenEndgameSummary();
		});
		_intermissionRecap = new IntermissionRecapOverlay(canvas, hudTheme, () =>
		{
			_autoNextOutroActive = false;
			_autoNextRoundEnabled = false;
			OpenEndgameSummary();
		});
		ApplyBroadcastModeVisibility();

		// 顶层构建终局总结大屏、抗灾资料馆、跨轮演化大屏、保密危机线索观察窗、开局三阶段预热 Loading 罩层与退出确认弹窗
		BuildEndgameOverlay(canvas, hudTheme);
		BuildArchiveLibraryOverlay(canvas, hudTheme);
		BuildEvolutionOverlay(canvas, hudTheme);
		BuildCrisisOverlay(canvas, hudTheme);
		BuildPreloadOverlay(canvas, hudTheme);
		BuildExitConfirmOverlay(canvas, hudTheme);
	}

	private void BuildExitConfirmOverlay(CanvasLayer canvas, Theme hudTheme)
	{
		_exitConfirmBackdrop = new ColorRect
		{
			Name = "ExitConfirmBackdrop",
			Visible = false,
			Color = new Color(0.02f, 0.04f, 0.08f, 0.68f),
			MouseFilter = Control.MouseFilterEnum.Stop
		};
		_exitConfirmBackdrop.SetAnchorsPreset(Control.LayoutPreset.FullRect);
		_exitConfirmBackdrop.GuiInput += @event =>
		{
			if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
				_exitConfirmBackdrop.Visible = false;
		};
		canvas.AddChild(_exitConfirmBackdrop);

		var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
		_exitConfirmBackdrop.AddChild(center);

		var card = new PanelContainer
		{
			Theme = hudTheme,
			CustomMinimumSize = new Vector2(440f, 0f),
			MouseFilter = Control.MouseFilterEnum.Stop
		};
		card.AddThemeStyleboxOverride("panel", new StyleBoxFlat
		{
			BgColor = new Color(0.06f, 0.09f, 0.14f, 0.96f),
			BorderColor = new Color(0.92f, 0.36f, 0.36f, 0.72f),
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			CornerRadiusTopLeft = 14, CornerRadiusTopRight = 14,
			CornerRadiusBottomLeft = 14, CornerRadiusBottomRight = 14,
			ContentMarginLeft = 24, ContentMarginRight = 24, ContentMarginTop = 20, ContentMarginBottom = 20
		});
		center.AddChild(card);

		var vbox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		vbox.AddThemeConstantOverride("separation", 12);
		card.AddChild(vbox);

		var titleLbl = new Label
		{
			Text = "确认退出？",
			HorizontalAlignment = HorizontalAlignment.Left
		};
		titleLbl.AddThemeFontSizeOverride("font_size", 18);
		titleLbl.AddThemeColorOverride("font_color", new Color(0.98f, 0.92f, 0.92f));
		vbox.AddChild(titleLbl);

		var descLbl = new Label
		{
			Text = "退出游戏将结束当前推演、保存运行日志并停止本地互动网关。若只需显示窗口边框与任务栏，可选择「退出全屏」。",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			CustomMinimumSize = new Vector2(392f, 0f)
		};
		descLbl.AddThemeFontSizeOverride("font_size", 13);
		descLbl.AddThemeColorOverride("font_color", new Color(0.80f, 0.86f, 0.94f));
		vbox.AddChild(descLbl);

		var hintLbl = new Label
		{
			Text = "快捷键：F11 / Alt+Enter 切换全屏 · Esc 取消",
			AutowrapMode = TextServer.AutowrapMode.WordSmart
		};
		hintLbl.AddThemeFontSizeOverride("font_size", 11);
		hintLbl.AddThemeColorOverride("font_color", new Color(0.58f, 0.68f, 0.80f));
		vbox.AddChild(hintLbl);

		var btnRow = new HBoxContainer
		{
			Alignment = BoxContainer.AlignmentMode.End,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		btnRow.AddThemeConstantOverride("separation", 10);
		vbox.AddChild(btnRow);

		_btnExitCancel = CreateCompactButton("取消", 13, new Color(0.88f, 0.92f, 0.98f));
		_btnExitCancel.CustomMinimumSize = new Vector2(84f, 34f);
		_btnExitCancel.Pressed += () => _exitConfirmBackdrop.Visible = false;
		btnRow.AddChild(_btnExitCancel);

		_btnExitToggleFullscreen = CreateCompactButton("退出全屏", 13, new Color(0.76f, 0.90f, 1.0f));
		_btnExitToggleFullscreen.CustomMinimumSize = new Vector2(102f, 34f);
		_btnExitToggleFullscreen.Pressed += () =>
		{
			_exitConfirmBackdrop.Visible = false;
			ToggleWindowFullscreen();
		};
		btnRow.AddChild(_btnExitToggleFullscreen);

		var btnConfirmQuit = CreateCompactButton("退出游戏", 13, Colors.White);
		btnConfirmQuit.CustomMinimumSize = new Vector2(104f, 34f);
		ApplyDangerButtonStyle(btnConfirmQuit, solid: true);
		btnConfirmQuit.Pressed += () =>
		{
			// GetTree().Quit() 会触发场景树正常销毁与 _ExitTree()，自动完成日志落盘与网关释放
			GetTree().Quit();
		};
		btnRow.AddChild(btnConfirmQuit);
	}

	private void BuildPreloadOverlay(CanvasLayer canvas, Theme hudTheme)
	{
		_loadingBackdrop = new ColorRect
		{
			Name = "PreloadLoadingBackdrop",
			Visible = false,
			Color = new Color(0.03f, 0.05f, 0.10f, 0.68f),
			MouseFilter = Control.MouseFilterEnum.Stop
		};
		_loadingBackdrop.SetAnchorsPreset(Control.LayoutPreset.FullRect);
		canvas.AddChild(_loadingBackdrop);

		var center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
		_loadingBackdrop.AddChild(center);

		var card = CreateGlassPanel(hudTheme, alpha: 0.94f, padX: 24, padY: 20, radius: 14);
		card.CustomMinimumSize = new Vector2(560f, 0f);
		center.AddChild(card);

		var vbox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		vbox.AddThemeConstantOverride("separation", 10);
		card.AddChild(vbox);

		_lblLoadingTitle = new Label
		{
			Text = "⏳ 沙盒世界预热中...",
			HorizontalAlignment = HorizontalAlignment.Left
		};
		_lblLoadingTitle.AddThemeFontSizeOverride("font_size", 20);
		_lblLoadingTitle.AddThemeColorOverride("font_color", new Color(0.95f, 0.98f, 1.0f));
		vbox.AddChild(_lblLoadingTitle);

		_lblLoadingEngine = new Label
		{
			Text = "正在初始化大模型引擎...",
			AutowrapMode = TextServer.AutowrapMode.WordSmart
		};
		_lblLoadingEngine.AddThemeFontSizeOverride("font_size", 12);
		_lblLoadingEngine.AddThemeColorOverride("font_color", new Color(0.56f, 0.84f, 1.0f));
		vbox.AddChild(_lblLoadingEngine);

		var progRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		progRow.AddThemeConstantOverride("separation", 10);
		_barLoadingProgress = new ProgressBar
		{
			MinValue = 0,
			MaxValue = 100,
			Value = 5,
			ShowPercentage = false,
			CustomMinimumSize = new Vector2(0, 14),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ShrinkCenter
		};
		var fillStyle = new StyleBoxFlat { BgColor = new Color(0.22f, 0.74f, 0.98f, 1.0f) };
		fillStyle.SetCornerRadiusAll(6);
		var bgStyle = new StyleBoxFlat { BgColor = new Color(0.11f, 0.16f, 0.26f, 0.95f) };
		bgStyle.SetCornerRadiusAll(6);
		_barLoadingProgress.AddThemeStyleboxOverride("fill", fillStyle);
		_barLoadingProgress.AddThemeStyleboxOverride("background", bgStyle);
		progRow.AddChild(_barLoadingProgress);

		_lblLoadingPercent = new Label { Text = "5%", CustomMinimumSize = new Vector2(44, 0), HorizontalAlignment = HorizontalAlignment.Right };
		_lblLoadingPercent.AddThemeFontSizeOverride("font_size", 13);
		_lblLoadingPercent.AddThemeColorOverride("font_color", new Color(0.75f, 0.92f, 1.0f));
		progRow.AddChild(_lblLoadingPercent);
		vbox.AddChild(progRow);

		var stepsBox = CreateSubCard(vbox, "开局三阶段预热状态（冻结时钟 · 零倒计时损耗）");
		_lblLoadingSteps = new Label
		{
			Text = "⏳ 正在准备...",
			AutowrapMode = TextServer.AutowrapMode.WordSmart
		};
		_lblLoadingSteps.AddThemeFontSizeOverride("font_size", 13);
		_lblLoadingSteps.AddThemeColorOverride("font_color", new Color(0.88f, 0.93f, 0.98f));
		stepsBox.AddChild(_lblLoadingSteps);

		var liveBox = CreateSubCard(vbox, "实时觉醒动态");
		_lblLoadingLive = new Label
		{
			Text = "⚡ 正在连接 AI 引擎...",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			CustomMinimumSize = new Vector2(0, 74)
		};
		_lblLoadingLive.AddThemeFontSizeOverride("font_size", 12);
		_lblLoadingLive.AddThemeColorOverride("font_color", new Color(0.78f, 0.86f, 0.96f));
		liveBox.AddChild(_lblLoadingLive);

		var actionRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		actionRow.AddThemeConstantOverride("separation", 8);
		_btnSkipLoading = new Button
		{
			Text = "⏳ 等待灾难、线索与首批核心灵魂就绪后可提前进入...",
			Disabled = true,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			CustomMinimumSize = new Vector2(0, 34)
		};
		_btnSkipLoading.AddThemeFontSizeOverride("font_size", 12);
		ApplyPrimaryCtaStyle(_btnSkipLoading);
		_btnSkipLoading.Pressed += () => FinishPreloadPhase(skipped: true);
		actionRow.AddChild(_btnSkipLoading);

		_btnLoadingSwitchMock = CreateCompactButton("🎭 离线演示秒进", 12, new Color(0.86f, 0.90f, 0.96f));
		_btnLoadingSwitchMock.CustomMinimumSize = new Vector2(118, 34);
		_btnLoadingSwitchMock.Pressed += () =>
		{
			int mockIdx = _llmPresetOptions.FindIndex(p => p.Mode == LLMRunMode.DemoMock);
			if (mockIdx >= 0 && _optLlmTrack != null)
			{
				_optLlmTrack.Selected = mockIdx;
				ApplySelectedLlmTrack(mockIdx);
			}
			FinishPreloadPhase(skipped: false);
		};
		actionRow.AddChild(_btnLoadingSwitchMock);
		vbox.AddChild(actionRow);
	}

	private void BuildLiveChatFeed(VBoxContainer parent, Theme hudTheme)
	{
		_chatFeedPanel = CreateGlassPanel(hudTheme, alpha: 0.88f, padX: 10, padY: 7, radius: 10);
		_chatFeedPanel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_chatFeedPanel.SizeFlagsVertical = Control.SizeFlags.ShrinkEnd;
		_chatFeedPanel.ClipContents = true;
		parent.AddChild(_chatFeedPanel);

		var root = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		root.AddThemeConstantOverride("separation", 5);
		_chatFeedPanel.AddChild(root);

		var header = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		var lblTitle = new Label
		{
			Text = "💬 全城实时动态·互动·推举与死讯广场（点击定位）",
			ClipText = true,
			TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lblTitle.AddThemeFontSizeOverride("font_size", 12);
		lblTitle.AddThemeColorOverride("font_color", new Color(0.56f, 0.88f, 1.0f));
		header.AddChild(lblTitle);

		_btnToggleChatFeed = CreateCompactButton("收起", 11);
		_btnToggleChatFeed.Pressed += () =>
		{
			_chatFeedExpanded = !_chatFeedExpanded;
			_chatFeedScroll.Visible = _chatFeedExpanded;
			_btnToggleChatFeed.Text = _chatFeedExpanded ? "收起" : "展开";
		};
		header.AddChild(_btnToggleChatFeed);
		root.AddChild(header);

		// 实时单人 SSE 流式思考呼吸胶囊条
		var streamPill = CreateBadgeContainer(new Color(0.14f, 0.12f, 0.24f, 0.90f), new Color(0.62f, 0.52f, 0.96f, 0.45f));
		streamPill.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		root.AddChild(streamPill);

		_lblStreamThinkingBar = new Label
		{
			Text = "⚡ 单人流式就绪：等待第一位独立灵魂开始思考...",
			ClipText = true,
			TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblStreamThinkingBar.AddThemeFontSizeOverride("font_size", 12);
		_lblStreamThinkingBar.AddThemeColorOverride("font_color", new Color(0.86f, 0.80f, 1.0f));
		streamPill.AddChild(_lblStreamThinkingBar);

		_chatFeedScroll = new ScrollContainer
		{
			CustomMinimumSize = new Vector2(0, 128),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		root.AddChild(_chatFeedScroll);

		_chatFeedList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_chatFeedList.AddThemeConstantOverride("separation", 3);
		_chatFeedScroll.AddChild(_chatFeedList);
	}

	private void AppendChatFeedRow(SpeechEventArgs evt)
	{
		if (_chatFeedList == null) return;

		var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		row.AddThemeConstantOverride("separation", 6);

		var icon = new TextureRect
		{
			Texture = StickerTextureLibrary.GetSticker(evt.StickerId),
			CustomMinimumSize = new Vector2(26, 26),
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
			StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
			SizeFlagsVertical = Control.SizeFlags.ShrinkCenter
		};
		row.AddChild(icon);

		string badge = evt.IsKol ? $"👑{evt.NpcName}({evt.Occupation})" : $"{evt.NpcName}({evt.Occupation})";
		string replyPart = !string.IsNullOrWhiteSpace(evt.ReplyToName) ? $" ↩@{evt.ReplyToName}:" : ":";
		string visionTag = !string.IsNullOrWhiteSpace(evt.VisualObservation) ? " [👁️现场]" : "";

		int speakerId = evt.NpcId;
		var btn = new Button
		{
			Alignment = HorizontalAlignment.Left,
			ClipText = true,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			CustomMinimumSize = new Vector2(0, 26),
			Text = $" {badge}{replyPart} 「{evt.SpeechBubble}」{visionTag}"
		};
		btn.AddThemeFontSizeOverride("font_size", 12);
		if (evt.IsKol)
			btn.AddThemeColorOverride("font_color", new Color(1.0f, 0.90f, 0.56f));
		btn.Pressed += () => FocusNpcById(speakerId);
		row.AddChild(btn);

		_chatFeedList.AddChild(row);
		_chatFeedList.MoveChild(row, 0);

		TrimChatFeedRows();
	}

	private void DrainCelebrationEvents()
	{
		if (_engine == null || _engine.PendingCelebrationEvents.Count == 0) return;

		bool hasGrand = false;
		SimulationEngine.CelebrationEvent grandEvt = default;
		for (int i = 0; i < _engine.PendingCelebrationEvents.Count; i++)
		{
			var ev = _engine.PendingCelebrationEvents[i];
			if (ev.IsGrandVictory)
			{
				hasGrand = true;
				grandEvt = ev;
			}
			else
			{
				_broadcastHud?.ShowCenterMilestone(false, ev.SolvedCount, ev.TotalCount, ev.Title, ev.SolverSummary);
				_audioManager?.PlayEventSfx("clue_cleared");
				_worldRenderer.TriggerCelebrationBurst(_engine, ev.X, ev.Z, isGrandVictory: false);
				_broadcastBus.Publish(new BroadcastEvent(
					BroadcastEventTier.A_Drama, 92, "clue_cleared",
					$"线索突破({ev.SolvedCount}/{ev.TotalCount})：{ev.SolverSummary} 攻克【{ev.Title}】",
					ev.LeadNpcId, ev.X, ev.Z, true, _broadcastClockSec));
			}
		}
		_engine.PendingCelebrationEvents.Clear();

		if (hasGrand)
		{
			_audioManager?.PlayEventSfx("victory_cheer");
			_broadcastHud?.ShowCenterMilestone(true, grandEvt.SolvedCount, grandEvt.TotalCount, grandEvt.Title, $"{grandEvt.AliveCount}/{grandEvt.TotalAgents} 市民幸存");
			_worldRenderer.StartGrandCelebrationShow(_engine, durationSec: 18.0f);
		}
	}

	private void DrainKaijuBroadcastEvents()
	{
		if (_engine == null || _engine.PendingKaijuBroadcastEvents.Count == 0) return;

		for (int i = 0; i < _engine.PendingKaijuBroadcastEvents.Count; i++)
		{
			var ev = _engine.PendingKaijuBroadcastEvents[i];
			var tier = ev.IsCritical || ev.Kind != KaijuEventKind.Ability
				? BroadcastEventTier.S_Cataclysm
				: BroadcastEventTier.A_Drama;
			int prio = tier == BroadcastEventTier.S_Cataclysm ? 98 : 88;
			string category = $"kaiju_{ev.Kind.ToString().ToLowerInvariant()}";
			_broadcastBus.Publish(new BroadcastEvent(
				tier,
				prio,
				category,
				$"{ev.ArchetypeName}：{ev.Detail}",
				-1,
				ev.WorldX,
				ev.WorldZ,
				ForceCameraCut: true,
				_broadcastClockSec));

			if (ev.Detail.Contains("登岸", StringComparison.Ordinal))
				_worldRenderer.TriggerWaterSplashRing(_engine, ev.WorldX, ev.WorldZ, radius: 30f);
			if (ev.Kind is KaijuEventKind.Spawn or KaijuEventKind.Ability)
				_audioManager?.PlayEventSfx("kaiju_roar");
		}
		_engine.PendingKaijuBroadcastEvents.Clear();
	}

	/// <summary>
	/// 全灾种统一登场与满破拦截演出编排：强锁 S 级运镜 + FOV 冲击脉冲 + 衰减震屏 + 3s 红金/蓝金告警标题带 + 撞击帧 P0 零扣时目击发言
	/// </summary>
	private void ProcessDisasterOnsetCinematics(float dt)
	{
		if (_engine == null) return;
		// 监听直升机起飞瞬间：强切至城市上空直升机追踪视角 + 播放由近及远螺旋桨音效
		var curPadState = _engine.Helipad.State;
		if (_lastHelipadState != Core.Simulation.World.EvacAircraftState.Departed && curPadState == Core.Simulation.World.EvacAircraftState.Departed)
		{
			_autoDirector.TriggerHeliTakeoffShot(_engine.Helipad.X, _engine.Helipad.Z);
			_audioManager?.PlayHeliTakeoff();
			_broadcastBus.Publish(new BroadcastEvent(
				BroadcastEventTier.S_Cataclysm, 99, "heli_takeoff",
				$"应急直升机已载 {_engine.Helipad.DepartedNpcIds.Count} 人升空脱离受灾城市！",
				-1, _engine.Helipad.X, _engine.Helipad.Z, ForceCameraCut: false, _broadcastClockSec));
		}
		_lastHelipadState = curPadState;
		if (_worldRenderer.IsHeliTakeoffActive)
			_audioManager?.UpdateHeliTakeoffDistance(_worldRenderer.ActiveHeliTakeoffElapsedSec / 9.0f);

		// 载具聚焦分车型引擎/警笛音效（仅在聚焦乘车 NPC 且非全景/起飞镜头时播放，切换离开自动淡出）
		string? focusedVehAudioKey = null;
		float focusedVehSpeedRatio = 0f;
		var shotKindNow = _autoDirector.CurrentShot?.Kind;
		bool allowVehAudio = !_isBroadcastMode || shotKindNow is DirectorShotKind.NpcCloseup or DirectorShotKind.NpcFollowMid;
		if (allowVehAudio && _selectedNpcId >= 0 && _selectedNpcId < _engine.Agents.Count && !_engine.IsCompleted)
		{
			var focusNpc = _engine.Agents[_selectedNpcId];
			if (focusNpc.IsAlive && focusNpc.VehicleId is int vid && vid >= 0 && vid < _engine.Vehicles.Count)
			{
				var veh = _engine.Vehicles[vid];
				focusedVehAudioKey = veh.Type switch
				{
					VehicleType.EmergencyRescue => "veh_emergency_loop",
					VehicleType.EvacuationBus => "veh_van_loop",
					VehicleType.OffRoad => "veh_suv_loop",
					_ => "veh_car_loop"
				};
				focusedVehSpeedRatio = Math.Clamp(veh.CurrentSpeedMps / 16.0f, 0f, 1.2f);
			}
		}
		_audioManager?.SetFocusedVehicleAudio(focusedVehAudioKey, focusedVehSpeedRatio, dt);

		var onset = _engine.OnsetDirector;
		var bgmStage = _engine.EndState == SimulationEndState.DisasterAvertedVictory
			? BgmPhase.Calm
			: (_engine.RemainingCountdownHours <= 0f
				? BgmPhase.Calamity
				: (_engine.RemainingCountdownHours <= 8.0f ? BgmPhase.Tension : BgmPhase.Calm));
		_audioManager?.SetBgmStage(bgmStage);
		_audioManager?.SetAmbientScene(ResolveCurrentAmbientScene(), _isPreloading);
		var startPlan = onset.ConsumePresentationStartPlan();
		if (startPlan != null)
		{
			_autoDirector.TriggerOnsetCinematicShot(startPlan);
			_broadcastHud?.ShowOnsetBanner(startPlan);
			_audioManager?.PlayEventSfx(startPlan.IsMitigated ? "victory_cheer" : "alarm");
			_worldRenderer.TriggerOnsetFamilyVfx(_engine, startPlan, _cloudCpuLiteMode);
			if (!_cloudCpuLiteMode)
			{
				float trauma = startPlan.IsMitigated ? 0.9f
					: (startPlan.Family is DisasterOnsetFamily.QuakeRift or DisasterOnsetFamily.MeteorVolcanoBomb ? 2.6f : 1.7f);
				_camera.TriggerCameraTrauma(trauma, startPlan.IsMitigated ? 0.6f : 1.25f);
				_camera.TriggerFovImpulse(23.5f, 0.95f);
			}
			_broadcastBus.Publish(new BroadcastEvent(
				BroadcastEventTier.S_Cataclysm,
				100,
				startPlan.IsMitigated ? "onset_mitigated" : "onset_strike",
				$"{startPlan.TitleText}：{startPlan.SubtitleText}",
				-1, startPlan.FocusX, startPlan.FocusZ, ForceCameraCut: true, _broadcastClockSec));
		}

		while (_engine.PendingOnsetImpactWitnesses.Count > 0)
		{
			var w = _engine.PendingOnsetImpactWitnesses.Dequeue();
			if (!_cloudCpuLiteMode)
			{
				_camera.TriggerCameraTrauma(2.1f, 0.85f);
				_camera.TriggerFovImpulse(23.5f, 0.65f);
			}
			if (w.WitnessNpcId >= 0 && w.WitnessNpcId < _engine.Agents.Count)
			{
				var npc = _engine.Agents[w.WitnessNpcId];
				_lastFocalSpeakerId = npc.Id; // 灾变广角全景结束后立刻无缝切向这位目击市民特写
				string reaction = $"天啊！{w.Plan.TitleText}！快撤！";
				_broadcastHud?.ShowImpactWitnessSubtitle34(npc.Name, _contentGuard.SanitizeBroadcastText(reaction));
				_audioManager?.PlayEventSfx("onset_impact");
				_llmScheduler.EnqueueLiveSponsorP0Response(npc.Id, $"[灾爆目击] {w.Plan.TitleText}");
			}
		}

		// 更新只读叙事焦点池、15s 断流诚实空镜兜底与焦点人物 2 字意图微标
		if (_engine != null && _broadcastHud != null)
		{
			bool hasLiveStreamPending = _llmScheduler.Mode != LLMRunMode.DemoMock && _llmScheduler.Gate.InFlightCount > 0;
			int curOk = _llmScheduler.Client.SucceededRequests;
			int curFail = _llmScheduler.Client.FailedRequests + _llmScheduler.Client.TimedOutRequests;
			if (curOk > _lastHealthSucceededCount)
			{
				_lastHealthSucceededCount = curOk;
				_healthMonitor.NotifyFirstTokenOrSuccess(_broadcastClockSec);
			}
			if (curFail > _lastHealthFailedCount)
			{
				_lastHealthFailedCount = curFail;
				_healthMonitor.NotifyFailure(_broadcastClockSec, "llm_request_failed_or_timeout");
			}
			_healthMonitor.Tick(_broadcastClockSec, hasLiveStreamPending);
			_broadcastHud.SetOutageBanner(_llmScheduler.Mode == LLMRunMode.DemoMock ? null : _healthMonitor.HonestOutageBanner);

			var focusPool = _narrativeDirector.RefreshFocusPool(_engine);
			if (focusPool.Count > 0)
			{
				var weights = new Dictionary<int, int>(focusPool.Count);
				for (int i = 0; i < focusPool.Count; i++)
					weights[focusPool[i].NpcId] = focusPool[i].PriorityScore;
				_autoDirector.UpdateNarrativeFocusPool(weights);
			}
			else
			{
				_autoDirector.UpdateNarrativeFocusPool(null);
			}

			// 每 30s 定时保存一次崩溃取证 Checkpoint 快照（仅用于故障后审计与进度复盘，重启仍开新局）
			_checkpointSaveAccumSec += dt;
			if (_checkpointSaveAccumSec >= 30.0f && _telemetryLogger != null && !_engine.IsCompleted && _llmScheduler.Mode != LLMRunMode.DemoMock)
			{
				_checkpointSaveAccumSec = 0f;
				string ckptPath = System.IO.Path.Combine(_telemetryLogger.LogDirectory, "checkpoint_latest.json");
				var snap = new SimulationCheckpoint(
					_telemetryLogger.RunId,
					DateTimeOffset.UtcNow,
					_engine.Config.Seed,
					_engine.GenerationNumber,
					_engine.Agents.Count,
					_activeDisasterTitle,
					_engine.ElapsedSimHours,
					_engine.RemainingCountdownHours,
					_engine.AliveCount,
					_engine.CrisisPlan?.SolvedStepCount ?? 0,
					_engine.CrisisPlan?.TotalStepCount ?? 0,
					_engine.SupermarketStockDays,
					_engine.Helipad.FuelPercent,
					_engine.Helipad.IsInspected);
				LiveHealthMonitor.SaveCheckpoint(ckptPath, snap);
			}
			bool isNpcShot = _autoDirector.CurrentShot?.Kind is DirectorShotKind.NpcCloseup or DirectorShotKind.NpcFollowMid;
			if (isNpcShot && _selectedNpcId >= 0 && _selectedNpcId < _engine.Agents.Count)
			{
				var fa = _engine.Agents[_selectedNpcId];
				string intentChip = fa.IsBoardedEvacAircraft ? "登机"
					: fa.ShelteredInId.HasValue ? "避难"
					: fa.ActiveTaskKind switch
					{
						NpcTaskKind.Supply => "筹粮",
						NpcTaskKind.Medical => "救护",
						NpcTaskKind.Research => "排查",
						NpcTaskKind.Repair => ((fa.X - _engine.Helipad.X) * (fa.X - _engine.Helipad.X) + (fa.Z - _engine.Helipad.Z) * (fa.Z - _engine.Helipad.Z) <= 45f * 45f ? "修坪" : "抢修"),
						NpcTaskKind.Rescue => "施救",
						NpcTaskKind.Command => "统筹",
						_ => fa.CurrentAction switch
						{
							ActionType.HoardSupplies => "筹粮",
							ActionType.Evacuate or ActionType.FleeDanger => "撤离",
							ActionType.FortifyShelter => "避难",
							_ => ""
						}
					};
				_broadcastHud.UpdateFocusIntentBadge(intentChip);
			}
			else
			{
				_broadcastHud.UpdateFocusIntentBadge(string.Empty);
			}
		}

		_broadcastHud?.UpdateOnsetOverlay(dt, onset.State != DisasterOnsetCinematicState.None);
	}

	private void DrainWorldFeedToChatPlaza()
	{
		if (_engine == null || _chatFeedList == null) return;
		while (_engine.PendingUiFeedEvents.Count > 0)
		{
			var evt = _engine.PendingUiFeedEvents.Dequeue();
			AppendWorldEventRow(evt);
			_broadcastBus.TryPublishClassified(
				evt.Text,
				evt.PrimaryNpcId,
				evt.WorldX,
				evt.WorldZ,
				_broadcastClockSec,
				isFeaturedHero: evt.PrimaryNpcId == _selectedNpcId);
		}
	}

	private void AppendWorldEventRow(WorldFeedEvent evt)
	{
		if (_chatFeedList == null) return;

		var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		row.AddThemeConstantOverride("separation", 6);

		var icon = new TextureRect
		{
			Texture = StickerTextureLibrary.GetSticker(evt.StickerId),
			CustomMinimumSize = new Vector2(26, 26),
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
			StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
			SizeFlagsVertical = Control.SizeFlags.ShrinkCenter
		};
		row.AddChild(icon);

		var btn = new Button
		{
			Alignment = HorizontalAlignment.Left,
			ClipText = true,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			CustomMinimumSize = new Vector2(0, 26),
			Text = $" {evt.Text}"
		};
		btn.AddThemeFontSizeOverride("font_size", 12);
		Color rowColor = evt.Kind switch
		{
			WorldFeedKind.Death     => new Color(1.0f, 0.48f, 0.46f), // 死讯/尸变：醒目珊瑚红
			WorldFeedKind.Conflict  => new Color(1.0f, 0.68f, 0.34f), // 争斗/抢粮/暗算：亮橙红
			WorldFeedKind.Alliance  => new Color(0.54f, 0.96f, 0.74f), // 结盟/入伙：亮青绿
			_                       => new Color(0.68f, 0.90f, 1.0f)  // 造物/进馆/建派：天蓝
		};
		btn.AddThemeColorOverride("font_color", rowColor);

		int targetNpcId = evt.PrimaryNpcId;
		float wx = evt.WorldX;
		float wz = evt.WorldZ;
		btn.Pressed += () =>
		{
			if (targetNpcId >= 0 && _engine != null && targetNpcId < _engine.Agents.Count)
			{
				FocusNpcById(targetNpcId);
			}
			else if (_engine != null)
			{
				_followSelectedNpc = false;
				float sy = _engine.Layout.SampleTerrainHeight(wx, wz);
				_camera.FocusTarget = new Vector3(wx, sy + 1f, wz);
				_camera.Distance = Mathf.Min(_camera.Distance, MiniatureBattlefieldConfig.CloseupZoomMeters);
				_camera.UpdateTransform();
			}
		};
		row.AddChild(btn);

		_chatFeedList.AddChild(row);
		_chatFeedList.MoveChild(row, 0);
		TrimChatFeedRows();
	}

	private void TrimChatFeedRows()
	{
		while (_chatFeedList.GetChildCount() > 18)
		{
			var oldest = _chatFeedList.GetChild(_chatFeedList.GetChildCount() - 1);
			_chatFeedList.RemoveChild(oldest);
			oldest.QueueFree();
		}
	}

	private void BuildNewsBanner(VBoxContainer parent, Theme hudTheme)
	{
		_newsBannerPanel = new PanelContainer
		{
			Theme = hudTheme,
			Visible = false,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
		};
		_newsBannerStyle = new StyleBoxFlat
		{
			BgColor = new Color(0.16f, 0.08f, 0.08f, 0.92f),
			CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
			CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
			BorderColor = new Color(1.0f, 0.45f, 0.35f, 0.85f),
			BorderWidthLeft = 2, BorderWidthRight = 2, BorderWidthTop = 2, BorderWidthBottom = 2,
			ContentMarginLeft = 14, ContentMarginRight = 12, ContentMarginTop = 8, ContentMarginBottom = 8
		};
		_newsBannerPanel.AddThemeStyleboxOverride("panel", _newsBannerStyle);
		parent.AddChild(_newsBannerPanel);

		var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		row.AddThemeConstantOverride("separation", 10);
		_newsBannerPanel.AddChild(row);

		_lblNewsBanner = new Label
		{
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblNewsBanner.AddThemeFontSizeOverride("font_size", 13);
		row.AddChild(_lblNewsBanner);

		_btnNewsLocate = CreateCompactButton("📍 定位", 12);
		_btnNewsLocate.Pressed += () =>
		{
			if (_activeNews is NewsAlertEvent evt)
			{
				float sy = _engine.Layout.SampleTerrainHeight(evt.WorldX, evt.WorldZ);
				_camera.FocusTarget = new Vector3(evt.WorldX, sy, evt.WorldZ);
				_camera.Distance = Mathf.Min(_camera.Distance, MiniatureBattlefieldConfig.MidZoomMeters);
				_camera.UpdateTransform();
			}
		};
		row.AddChild(_btnNewsLocate);
	}

	private void UpdateNewsBanner(float dt)
	{
		if (_engine?.Grid.PendingNewsAlerts.Count > 0)
		{
			var alerts = _engine.Grid.PendingNewsAlerts;
			for (int i = 0; i < alerts.Count; i++)
			{
				var a = alerts[i];
				// 紧急黑天鹅事件直接插队立刻显示
				if (a.Severity == NewsAlertSeverity.Critical)
				{
					ShowNewsAlertNow(a);
				}
				else if (_newsQueue.Count < 8)
				{
					_newsQueue.Enqueue(a);
				}
			}
			alerts.Clear();
		}

		if (_newsTimerSec > 0f)
		{
			_newsTimerSec -= dt;
			if (_newsTimerSec <= 0.8f)
				_newsBannerPanel.Modulate = new Color(1f, 1f, 1f, Mathf.Clamp(_newsTimerSec / 0.8f, 0f, 1f));
			else
				_newsBannerPanel.Modulate = Colors.White;

			if (_newsTimerSec <= 0f)
				_newsBannerPanel.Visible = false;
		}

		if (_newsTimerSec <= 0f && _newsQueue.Count > 0)
			ShowNewsAlertNow(_newsQueue.Dequeue());
	}

	private void ShowNewsAlertNow(NewsAlertEvent evt)
	{
		_activeNews = evt;
		_newsTimerSec = evt.Severity == NewsAlertSeverity.Critical ? 6.5f : 4.8f;
		_lblNewsBanner.Text = evt.Headline;

		switch (evt.Severity)
		{
			case NewsAlertSeverity.Critical:
				_newsBannerStyle.BgColor = new Color(0.28f, 0.05f, 0.07f, 0.95f);
				_newsBannerStyle.BorderColor = new Color(1.0f, 0.30f, 0.28f, 0.95f);
				_lblNewsBanner.AddThemeColorOverride("font_color", new Color(1.0f, 0.86f, 0.78f));
				break;
			case NewsAlertSeverity.Warning:
				_newsBannerStyle.BgColor = new Color(0.22f, 0.14f, 0.04f, 0.94f);
				_newsBannerStyle.BorderColor = new Color(1.0f, 0.72f, 0.24f, 0.92f);
				_lblNewsBanner.AddThemeColorOverride("font_color", new Color(1.0f, 0.94f, 0.72f));
				break;
			default:
				_newsBannerStyle.BgColor = new Color(0.05f, 0.16f, 0.24f, 0.93f);
				_newsBannerStyle.BorderColor = new Color(0.32f, 0.84f, 1.0f, 0.88f);
				_lblNewsBanner.AddThemeColorOverride("font_color", new Color(0.84f, 0.97f, 1.0f));
				break;
		}

		_newsBannerPanel.Modulate = Colors.White;
		_newsBannerPanel.Visible = true;
	}

	private void BuildEndgameOverlay(CanvasLayer canvas, Theme hudTheme)
	{
		_endgameBackdrop = new ColorRect
		{
			Visible = false,
			Color = new Color(0.02f, 0.03f, 0.06f, 0.68f),
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f
		};
		// 点击弹窗外的暗色空白区域也可快捷关闭总结
		_endgameBackdrop.GuiInput += @event =>
		{
			if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
				_endgameBackdrop.Visible = false;
		};
		canvas.AddChild(_endgameBackdrop);

		// 使用纯视口百分比锚定 + ClipContents，彻底杜绝内容把窗口撑出屏幕底部导致无法关闭或无法滚动
		_endgamePanel = new PanelContainer
		{
			Theme = hudTheme,
			ClipContents = true,
			AnchorLeft = 0.07f, AnchorRight = 0.93f,
			AnchorTop = 0.04f, AnchorBottom = 0.96f,
			OffsetLeft = 0f, OffsetRight = 0f,
			OffsetTop = 0f, OffsetBottom = 0f
		};
		_endgamePanelStyle = new StyleBoxFlat
		{
			BgColor = new Color(0.05f, 0.08f, 0.14f, 0.97f),
			CornerRadiusTopLeft = 14, CornerRadiusTopRight = 14,
			CornerRadiusBottomLeft = 14, CornerRadiusBottomRight = 14,
			BorderColor = new Color(0.95f, 0.78f, 0.34f, 0.90f),
			BorderWidthLeft = 2, BorderWidthRight = 2, BorderWidthTop = 2, BorderWidthBottom = 2,
			ContentMarginLeft = 20, ContentMarginRight = 20, ContentMarginTop = 14, ContentMarginBottom = 14
		};
		_endgamePanel.AddThemeStyleboxOverride("panel", _endgamePanelStyle);
		_endgameBackdrop.AddChild(_endgamePanel);

		var rootBox = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		rootBox.AddThemeConstantOverride("separation", 8);
		_endgamePanel.AddChild(rootBox);

		// 1. 顶部固定标题栏（含右上角常驻关闭按钮，绝不被挤出视口）
		var headerRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		headerRow.AddThemeConstantOverride("separation", 10);
		rootBox.AddChild(headerRow);

		var headerSpacerLeft = new Control { CustomMinimumSize = new Vector2(72, 0) };
		headerRow.AddChild(headerSpacerLeft);

		var titleBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		titleBox.AddThemeConstantOverride("separation", 4);
		headerRow.AddChild(titleBox);

		_lblEndgameTitle = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center
		};
		_lblEndgameTitle.AddThemeFontSizeOverride("font_size", 22);
		titleBox.AddChild(_lblEndgameTitle);

		_lblEndgameSubtitle = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center,
			AutowrapMode = TextServer.AutowrapMode.WordSmart
		};
		_lblEndgameSubtitle.AddThemeFontSizeOverride("font_size", 14);
		_lblEndgameSubtitle.AddThemeColorOverride("font_color", new Color(0.78f, 0.88f, 0.98f));
		titleBox.AddChild(_lblEndgameSubtitle);

		var btnCloseTop = new Button
		{
			Text = "✖ 关闭",
			CustomMinimumSize = new Vector2(76, 34),
			SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
		};
		btnCloseTop.AddThemeColorOverride("font_color", new Color(1.0f, 0.65f, 0.62f));
		btnCloseTop.Pressed += () => _endgameBackdrop.Visible = false;
		headerRow.AddChild(btnCloseTop);

		rootBox.AddChild(new HSeparator());

		// 2. 中部统一整页可滚动区域（滚轮向下即可顺滑浏览全部死因统计、全部 KOL 势力与幸存者名录！）
		var bodyScroll = new ScrollContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		rootBox.AddChild(bodyScroll);

		var bodyVBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		bodyVBox.AddThemeConstantOverride("separation", 10);
		bodyScroll.AddChild(bodyVBox);

		var midRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		midRow.AddThemeConstantOverride("separation", 20);
		bodyVBox.AddChild(midRow);

		_lblEndgameStatsLeft = new Label
		{
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
		};
		_lblEndgameStatsLeft.AddThemeFontSizeOverride("font_size", 13);
		midRow.AddChild(_lblEndgameStatsLeft);

		_lblEndgameFactionsRight = new Label
		{
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
		};
		_lblEndgameFactionsRight.AddThemeFontSizeOverride("font_size", 13);
		_lblEndgameFactionsRight.AddThemeColorOverride("font_color", new Color(0.98f, 0.92f, 0.72f));
		midRow.AddChild(_lblEndgameFactionsRight);

		bodyVBox.AddChild(new HSeparator());

		_lblEndgameListHeader = new Label { Text = "👥 幸存者名录" };
		_lblEndgameListHeader.AddThemeFontSizeOverride("font_size", 15);
		_lblEndgameListHeader.AddThemeColorOverride("font_color", new Color(0.58f, 0.94f, 0.78f));
		bodyVBox.AddChild(_lblEndgameListHeader);

		_endgameListBox = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_endgameListBox.AddThemeConstantOverride("separation", 4);
		bodyVBox.AddChild(_endgameListBox);

		rootBox.AddChild(new HSeparator());

		// 3. 底部固定操作栏（永远锁定在弹窗最下方，绝不被挤出屏幕）
		var footerRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
		footerRow.AddThemeConstantOverride("separation", 16);
		rootBox.AddChild(footerRow);

		_btnEndgameNextGen = new Button
		{
			Text = "🧬 保留幸存者记忆开下一轮（新人补满）",
			CustomMinimumSize = new Vector2(280, 36)
		};
		_btnEndgameNextGen.AddThemeColorOverride("font_color", new Color(0.62f, 0.96f, 0.72f));
		_btnEndgameNextGen.Pressed += () => StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
		footerRow.AddChild(_btnEndgameNextGen);

		var btnViewEvo = new Button
		{
			Text = "🧬 跨轮演化分析",
			CustomMinimumSize = new Vector2(150, 36)
		};
		btnViewEvo.Pressed += () =>
		{
			_endgameBackdrop.Visible = false;
			OpenEvolutionViewer();
		};
		footerRow.AddChild(btnViewEvo);

		var btnInspectWorld = new Button
		{
			Text = "🔍 关闭查看世界 (ESC)",
			CustomMinimumSize = new Vector2(180, 36)
		};
		btnInspectWorld.Pressed += () => _endgameBackdrop.Visible = false;
		footerRow.AddChild(btnInspectWorld);
	}

	private void BuildArchiveLibraryOverlay(CanvasLayer canvas, Theme hudTheme)
	{
		_libraryBackdrop = new ColorRect
		{
			Visible = false,
			Color = new Color(0.02f, 0.03f, 0.07f, 0.72f),
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f
		};
		_libraryBackdrop.GuiInput += @event =>
		{
			if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
				_libraryBackdrop.Visible = false;
		};
		canvas.AddChild(_libraryBackdrop);

		var panel = new PanelContainer
		{
			Theme = hudTheme,
			ClipContents = true,
			AnchorLeft = 0.08f, AnchorRight = 0.92f,
			AnchorTop = 0.05f, AnchorBottom = 0.95f,
			OffsetLeft = 0f, OffsetRight = 0f,
			OffsetTop = 0f, OffsetBottom = 0f
		};
		var style = new StyleBoxFlat
		{
			BgColor = new Color(0.04f, 0.08f, 0.15f, 0.97f),
			CornerRadiusTopLeft = 14, CornerRadiusTopRight = 14,
			CornerRadiusBottomLeft = 14, CornerRadiusBottomRight = 14,
			BorderColor = new Color(0.38f, 0.80f, 1.0f, 0.90f),
			BorderWidthLeft = 2, BorderWidthRight = 2, BorderWidthTop = 2, BorderWidthBottom = 2,
			ContentMarginLeft = 20, ContentMarginRight = 20, ContentMarginTop = 14, ContentMarginBottom = 14
		};
		panel.AddThemeStyleboxOverride("panel", style);
		_libraryBackdrop.AddChild(panel);

		var root = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		root.AddThemeConstantOverride("separation", 8);
		panel.AddChild(root);

		var headerRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		headerRow.AddThemeConstantOverride("separation", 10);
		root.AddChild(headerRow);

		var btnLocateLib = new Button { Text = "📍 定位市中心资料馆", CustomMinimumSize = new Vector2(150, 34) };
		btnLocateLib.Pressed += () =>
		{
			_libraryBackdrop.Visible = false;
			_followSelectedNpc = false;
			if (_engine != null)
			{
				float lx = _engine.Layout.LibraryPoint.X;
				float lz = _engine.Layout.LibraryPoint.Z;
				float ly = _engine.Layout.SampleTerrainHeight(lx, lz);
				_camera.FocusTarget = new Vector3(lx, ly + 2f, lz);
				_camera.Distance = Mathf.Min(_camera.Distance, 78f);
				_camera.UpdateTransform();
			}
		};
		headerRow.AddChild(btnLocateLib);

		var titleBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		titleBox.AddThemeConstantOverride("separation", 3);
		headerRow.AddChild(titleBox);

		var lblTitle = new Label
		{
			Text = "📚 城市抗灾资料馆 — 历代高存活案例与演化流程档案",
			HorizontalAlignment = HorizontalAlignment.Center
		};
		lblTitle.AddThemeFontSizeOverride("font_size", 20);
		lblTitle.AddThemeColorOverride("font_color", new Color(0.56f, 0.90f, 1.0f));
		titleBox.AddChild(lblTitle);

		_lblLibrarySubtitle = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center,
			AutowrapMode = TextServer.AutowrapMode.WordSmart
		};
		_lblLibrarySubtitle.AddThemeFontSizeOverride("font_size", 13);
		_lblLibrarySubtitle.AddThemeColorOverride("font_color", new Color(0.78f, 0.88f, 0.98f));
		titleBox.AddChild(_lblLibrarySubtitle);

		var btnClose = new Button { Text = "✖ 关闭", CustomMinimumSize = new Vector2(76, 34) };
		btnClose.AddThemeColorOverride("font_color", new Color(1.0f, 0.65f, 0.62f));
		btnClose.Pressed += () => _libraryBackdrop.Visible = false;
		headerRow.AddChild(btnClose);

		root.AddChild(new HSeparator());

		var scroll = new ScrollContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		root.AddChild(scroll);

		_libraryCasesBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_libraryCasesBox.AddThemeConstantOverride("separation", 10);
		scroll.AddChild(_libraryCasesBox);
	}

	private void OpenArchiveLibraryViewer()
	{
		if (_archiveLibrary == null || _libraryCasesBox == null) return;

		var cases = _archiveLibrary.GetAllCasesSnapshot();
		int studiedNow = _engine?.ArchiveStudiesThisRun ?? 0;
		int taughtNow = _engine?.KnowledgeTeachingsThisRun ?? 0;
		_lblLibrarySubtitle.Text = $"两级索引馆藏：{cases.Count}/{DisasterArchiveLibrary.MaxTotalCases} 卷（每类保留 Top {DisasterArchiveLibrary.MaxCasesPerDisaster} · 向 AI 仅发 O(1) 轻量目录永不爆 8K） | 本局进馆 {studiedNow} 人 · 知识传授 {taughtNow} 次";

		foreach (Node child in _libraryCasesBox.GetChildren())
			child.QueueFree();

		if (cases.Count == 0)
		{
			int popCnt = _engine?.Agents.Count ?? GetSelectedPureAiPopulation();
			var emptyLbl = new Label
			{
				Text = $"📖 资料馆目前为空（尚未积累历史卷宗）。\n\n当本局演化结束时，生还者带出或发掘入库的文明记录与观察者复盘战报会沉淀于此。\n后续新局中，全城 {popCnt} 位独立 AI 将能够自主选择前往市中心【城市抗灾资料馆】查阅前代传世文献，一代代学会如何抵御各类灾难！",
				AutowrapMode = TextServer.AutowrapMode.WordSmart
			};
			emptyLbl.AddThemeFontSizeOverride("font_size", 14);
			emptyLbl.AddThemeColorOverride("font_color", new Color(0.84f, 0.92f, 1.0f));
			_libraryCasesBox.AddChild(emptyLbl);
		}
		else
		{
			for (int i = 0; i < cases.Count; i++)
			{
				var c = cases[i];
				var card = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
				card.AddThemeStyleboxOverride("panel", new StyleBoxFlat
				{
					BgColor = new Color(0.07f, 0.12f, 0.21f, 0.95f),
					CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
					CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
					BorderColor = c.SurvivalRatePercent >= 50f
						? new Color(0.98f, 0.80f, 0.32f, 0.80f)
						: new Color(0.42f, 0.72f, 0.95f, 0.55f),
					BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
					ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 10, ContentMarginBottom = 10
				});

				var sb = new StringBuilder();
				string codeBadge = string.IsNullOrWhiteSpace(c.IndexCode) ? $"#{i + 1}" : c.IndexCode;
				sb.AppendLine($"📜 索引 [{codeBadge}]：《{c.Title}》  |  存活 {c.Survivors}/{c.TotalPopulation} ({c.SurvivalRatePercent:F1}%)  |  安全区 {c.SafeZoneSurvivors}人  |  AI 借阅 {c.TimesStudiedByAi} 次");
				if (c.IndexTags != null && c.IndexTags.Count > 0)
					sb.AppendLine($"• 🏷️ 目录索引标签：{string.Join(" / ", c.IndexTags)}");
				if (!string.IsNullOrWhiteSpace(c.StrategyComparison))
					sb.AppendLine($"• 路线对比：{c.StrategyComparison}  |  胜出势力：{c.WinningFactionSummary}");
				if (c.EffectiveTools.Count > 0)
					sb.AppendLine($"• 实战工具：{string.Join("；", c.EffectiveTools)}");
				if (!string.IsNullOrWhiteSpace(c.MainDeathWarning))
					sb.AppendLine($"• 致命警示：{c.MainDeathWarning}");
				if (c.TimelineSteps.Count > 0)
				{
					sb.AppendLine("— 高存活流程关键日志 —");
					for (int s = 0; s < c.TimelineSteps.Count; s++)
					{
						var st = c.TimelineSteps[s];
						sb.AppendLine($"    [{st.FormatTimeLabel()}] [{st.Category}] {st.Summary}");
					}
				}

				var lbl = new Label
				{
					Text = sb.ToString().TrimEnd(),
					AutowrapMode = TextServer.AutowrapMode.WordSmart,
					SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
				};
				lbl.AddThemeFontSizeOverride("font_size", 13);
				card.AddChild(lbl);
				_libraryCasesBox.AddChild(card);
			}
		}

		_libraryBackdrop.Visible = true;
	}

	private void BuildEvolutionOverlay(CanvasLayer canvas, Theme hudTheme)
	{
		_evolutionBackdrop = new ColorRect
		{
			Visible = false,
			Color = new Color(0.02f, 0.04f, 0.06f, 0.74f),
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f
		};
		_evolutionBackdrop.GuiInput += @event =>
		{
			if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
				_evolutionBackdrop.Visible = false;
		};
		canvas.AddChild(_evolutionBackdrop);

		var panel = new PanelContainer
		{
			Theme = hudTheme,
			ClipContents = true,
			AnchorLeft = 0.07f, AnchorRight = 0.93f,
			AnchorTop = 0.04f, AnchorBottom = 0.96f,
			OffsetLeft = 0f, OffsetRight = 0f,
			OffsetTop = 0f, OffsetBottom = 0f
		};
		panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
		{
			BgColor = new Color(0.04f, 0.09f, 0.13f, 0.97f),
			CornerRadiusTopLeft = 14, CornerRadiusTopRight = 14,
			CornerRadiusBottomLeft = 14, CornerRadiusBottomRight = 14,
			BorderColor = new Color(0.45f, 0.92f, 0.65f, 0.90f),
			BorderWidthLeft = 2, BorderWidthRight = 2, BorderWidthTop = 2, BorderWidthBottom = 2,
			ContentMarginLeft = 20, ContentMarginRight = 20, ContentMarginTop = 14, ContentMarginBottom = 14
		});
		_evolutionBackdrop.AddChild(panel);

		var root = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		root.AddThemeConstantOverride("separation", 8);
		panel.AddChild(root);

		var headerRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		headerRow.AddThemeConstantOverride("separation", 10);
		root.AddChild(headerRow);

		var btnResetLineage = new Button { Text = "🔄 重置老兵传承(归第1轮)", CustomMinimumSize = new Vector2(180, 34) };
		btnResetLineage.AddThemeColorOverride("font_color", new Color(1.0f, 0.72f, 0.56f));
		btnResetLineage.Pressed += () =>
		{
			_lineageStore.ResetAllLineage();
			OpenEvolutionViewer();
			RefreshHudText();
		};
		headerRow.AddChild(btnResetLineage);

		var titleBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		titleBox.AddThemeConstantOverride("separation", 3);
		headerRow.AddChild(titleBox);

		var lblTitle = new Label
		{
			Text = "🧬 跨轮次幸存者代际传承与最优存活模式演化分析",
			HorizontalAlignment = HorizontalAlignment.Center
		};
		lblTitle.AddThemeFontSizeOverride("font_size", 20);
		lblTitle.AddThemeColorOverride("font_color", new Color(0.60f, 0.96f, 0.74f));
		titleBox.AddChild(lblTitle);

		_lblEvolutionSummary = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center,
			AutowrapMode = TextServer.AutowrapMode.WordSmart
		};
		_lblEvolutionSummary.AddThemeFontSizeOverride("font_size", 13);
		_lblEvolutionSummary.AddThemeColorOverride("font_color", new Color(0.84f, 0.94f, 0.98f));
		titleBox.AddChild(_lblEvolutionSummary);

		var btnClose = new Button { Text = "✖ 关闭", CustomMinimumSize = new Vector2(76, 34) };
		btnClose.AddThemeColorOverride("font_color", new Color(1.0f, 0.65f, 0.62f));
		btnClose.Pressed += () => _evolutionBackdrop.Visible = false;
		headerRow.AddChild(btnClose);

		root.AddChild(new HSeparator());

		var scroll = new ScrollContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		root.AddChild(scroll);

		_evolutionBodyBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_evolutionBodyBox.AddThemeConstantOverride("separation", 10);
		scroll.AddChild(_evolutionBodyBox);

		root.AddChild(new HSeparator());

		var footerRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
		footerRow.AddThemeConstantOverride("separation", 16);
		root.AddChild(footerRow);

		var btnNextRound = new Button { Text = "🧬 携带当前待命老兵开启下一轮（新人补满）", CustomMinimumSize = new Vector2(300, 36) };
		btnNextRound.AddThemeColorOverride("font_color", new Color(0.62f, 0.96f, 0.72f));
		btnNextRound.Pressed += () => StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
		footerRow.AddChild(btnNextRound);
	}

	private void OpenEvolutionViewer()
	{
		if (_lineageStore == null || _evolutionBodyBox == null) return;

		var analysis = _lineageStore.BuildCrossGenerationAnalysis();
		var history = _lineageStore.GetHistorySnapshot();
		var veterans = _lineageStore.GetActiveVeteransSnapshot();

		_lblEvolutionSummary.Text = analysis.ConclusionSummary;

		foreach (Node child in _evolutionBodyBox.GetChildren())
			child.QueueFree();

		// 1. 跨轮次各生存方式平均存活率冠军排行榜
		var rankSb = new StringBuilder();
		rankSb.AppendLine("【🏆 哪种自救方式活下来的人最多？（跨全部已完成轮次实测聚合）】");
		if (analysis.StrategyRankings.Count == 0)
		{
			rankSb.AppendLine(analysis.CompletedRounds > 0
				? $"  当前已完成 {analysis.CompletedRounds} 轮均在灾前成功化解，暂无灾爆期单干/抱团存活样本。"
				: "  尚未完成第 1 轮实验。每局结束后，幸存者会自动封存记忆进入下一轮，此处将实时汇总各路线的存活率高低！");
		}
		else
		{
			for (int i = 0; i < analysis.StrategyRankings.Count; i++)
			{
				var st = analysis.StrategyRankings[i];
				string medal = i == 0 ? "🥇冠军" : (i == 1 ? "🥈亚军" : (i == 2 ? "🥉季军" : $"#{i + 1}  "));
				int barLen = Math.Clamp((int)MathF.Round(st.AvgSurvivalRatePercent / 5f), 0, 20);
				string bar = new string('█', barLen) + new string('░', 20 - barLen);
				rankSb.AppendLine($"  {medal} {st.Label,-18} | {bar} {st.AvgSurvivalRatePercent,5:F1}% ({st.TotalSurvivors}/{st.TotalSamples}人次)");
			}
		}
		AddEvolutionCard(rankSb.ToString().TrimEnd(), new Color(0.45f, 0.92f, 0.65f, 0.72f));

		// 2. 历代存活率趋势表（第 1 轮 -> 第 N 轮，看经过多少轮演化达到最高存活）
		var histSb = new StringBuilder();
		histSb.AppendLine("【📈 逐轮存活率演化日志（观察需要经过多少轮达到最高存活）】");
		if (history.Count == 0)
		{
			histSb.AppendLine("  暂无历史轮次记录。");
		}
		else
		{
			string trendLine = string.Join(" → ", history.Select(h => $"第{h.GenerationNumber}轮:{h.SurvivalRatePercent:F0}%"));
			histSb.AppendLine($"  演化曲线：{trendLine}");
			histSb.AppendLine("");
			for (int i = history.Count - 1; i >= 0; i--)
			{
				var h = history[i];
				string peakTag = analysis.BestRun != null && analysis.BestRun.GenerationNumber == h.GenerationNumber ? " 🏆峰值" : "";
				string vetRate = h.VeteranStartCount > 0 ? $"老兵 {h.VeteranSurvivors * 100f / h.VeteranStartCount:F0}%({h.VeteranSurvivors}/{h.VeteranStartCount})" : "无老兵";
				string newRate = h.NewcomerStartCount > 0 ? $"新人 {h.NewcomerSurvivors * 100f / h.NewcomerStartCount:F0}%({h.NewcomerSurvivors}/{h.NewcomerStartCount})" : "无新人";
				string facStr = h.FactionTotal > 0 ? $"抱团 {h.FactionSurvivors * 100f / h.FactionTotal:F0}%" : "无派系";
				string soloStr = h.SoloTotal > 0 ? $"单干 {h.SoloSurvivors * 100f / h.SoloTotal:F0}%" : "";
				histSb.AppendLine($"  • 第{h.GenerationNumber}轮 [{h.DisasterType}] 存活 {h.Survivors}/{h.TotalPopulation} ({h.SurvivalRatePercent:F1}%){peakTag} | {vetRate} vs {newRate} | {facStr} {soloStr} | 当轮最优：{h.WinningMethodNote}");
			}
		}
		AddEvolutionCard(histSb.ToString().TrimEnd(), new Color(0.42f, 0.78f, 1.0f, 0.65f));

		// 3. 当前封存待命的跨世老兵名录（下一轮重开将带记忆直接回归，剩余名额由新人补满）
		var vetSb = new StringBuilder();
		int targetPop = GetSelectedPureAiPopulation();
		int nextNewcomers = Math.Max(0, targetPop - veterans.Count);
		vetSb.AppendLine($"【🏅 当前保留记忆的幸存老兵（共 {veterans.Count} 位，下轮开局自动回归 + 补充 {nextNewcomers} 位新人补满 {targetPop} 人）】");
		if (veterans.Count == 0)
		{
			vetSb.AppendLine("  当前无待命老兵（下一轮将全部由全新市民开启，但城市抗灾资料馆仍保留历史案例）。");
		}
		else
		{
			int showN = Math.Min(25, veterans.Count);
			for (int i = 0; i < showN; i++)
			{
				var v = veterans[i];
				string mem = v.CarryoverMemories.Count > 0 ? v.CarryoverMemories[0] : "保留灾难求生记忆";
				string toolNote = !string.IsNullOrWhiteSpace(v.BestToolHint) ? $" · 曾造【{v.BestToolHint}】" : "";
				vetSb.AppendLine($"  • 🏅已活{v.SurvivedRounds}轮 | {v.Name}({v.Occupation}){toolNote} | {mem}");
			}
			if (veterans.Count > showN)
				vetSb.AppendLine($"  ... 及另外 {veterans.Count - showN} 位保留记忆的幸存老兵");
		}
		AddEvolutionCard(vetSb.ToString().TrimEnd(), new Color(0.98f, 0.80f, 0.34f, 0.68f));

		_evolutionBackdrop.Visible = true;
	}

	private void AddEvolutionCard(string text, Color borderColor)
	{
		var card = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		card.AddThemeStyleboxOverride("panel", new StyleBoxFlat
		{
			BgColor = new Color(0.06f, 0.11f, 0.19f, 0.95f),
			CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
			CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
			BorderColor = borderColor,
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 10, ContentMarginBottom = 10
		});
		var lbl = new Label
		{
			Text = text,
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lbl.AddThemeFontSizeOverride("font_size", 13);
		card.AddChild(lbl);
		_evolutionBodyBox.AddChild(card);
	}

	private void BuildCrisisOverlay(CanvasLayer canvas, Theme hudTheme)
	{
		_crisisBackdrop = new ColorRect
		{
			Visible = false,
			Color = new Color(0.02f, 0.03f, 0.07f, 0.74f),
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f
		};
		_crisisBackdrop.GuiInput += @event =>
		{
			if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
				_crisisBackdrop.Visible = false;
		};
		canvas.AddChild(_crisisBackdrop);

		var panel = new PanelContainer
		{
			Theme = hudTheme,
			ClipContents = true,
			AnchorLeft = 0.10f, AnchorRight = 0.90f,
			AnchorTop = 0.06f, AnchorBottom = 0.94f,
			OffsetLeft = 0f, OffsetRight = 0f,
			OffsetTop = 0f, OffsetBottom = 0f
		};
		panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
		{
			BgColor = new Color(0.05f, 0.08f, 0.14f, 0.97f),
			CornerRadiusTopLeft = 14, CornerRadiusTopRight = 14,
			CornerRadiusBottomLeft = 14, CornerRadiusBottomRight = 14,
			BorderColor = new Color(1.0f, 0.80f, 0.36f, 0.90f),
			BorderWidthLeft = 2, BorderWidthRight = 2, BorderWidthTop = 2, BorderWidthBottom = 2,
			ContentMarginLeft = 20, ContentMarginRight = 20, ContentMarginTop = 14, ContentMarginBottom = 14
		});
		_crisisBackdrop.AddChild(panel);

		var root = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		root.AddThemeConstantOverride("separation", 8);
		panel.AddChild(root);

		var headerRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		root.AddChild(headerRow);

		var titleBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		headerRow.AddChild(titleBox);

		var lblTitle = new Label
		{
			Text = "🧩 灾前隐藏危机线索与 AI 自主破解进度（全程保密 · 突破或终局揭晓真相）",
			HorizontalAlignment = HorizontalAlignment.Center
		};
		lblTitle.AddThemeFontSizeOverride("font_size", 19);
		lblTitle.AddThemeColorOverride("font_color", new Color(1.0f, 0.86f, 0.48f));
		titleBox.AddChild(lblTitle);

		_lblCrisisSubtitle = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center,
			AutowrapMode = TextServer.AutowrapMode.WordSmart
		};
		_lblCrisisSubtitle.AddThemeFontSizeOverride("font_size", 13);
		_lblCrisisSubtitle.AddThemeColorOverride("font_color", new Color(0.78f, 0.88f, 0.98f));
		titleBox.AddChild(_lblCrisisSubtitle);

		var btnClose = new Button { Text = "✖ 关闭", CustomMinimumSize = new Vector2(76, 34) };
		btnClose.AddThemeColorOverride("font_color", new Color(1.0f, 0.65f, 0.62f));
		btnClose.Pressed += () => _crisisBackdrop.Visible = false;
		headerRow.AddChild(btnClose);

		root.AddChild(new HSeparator());

		var scroll = new ScrollContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		root.AddChild(scroll);

		_crisisBodyBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_crisisBodyBox.AddThemeConstantOverride("separation", 10);
		scroll.AddChild(_crisisBodyBox);
	}

	private void OpenCrisisViewer()
	{
		if (_engine == null || _crisisBodyBox == null) return;
		var plan = _engine.CrisisPlan;

		foreach (Node child in _crisisBodyBox.GetChildren())
			child.QueueFree();

		if (plan == null)
		{
			_lblCrisisSubtitle.Text = $"正在结合本局灾难与 {_engine.Agents.Count} 位居民职业特性动态生成隐藏危机蓝图...";
			_crisisBackdrop.Visible = true;
			return;
		}

		bool revealedAll = _engine.IsCompleted || plan.IsFullySolved;
		string sourceTag = plan.GeneratedByLlm ? "本地大模型本局动态随机原创" : "随机蓝图";
		string tierTag = plan.DifficultySpec.TierLabel;
		string deployTag = plan.FinalDeploymentActive
			? $" | 🔧 最终物理部署中 ({plan.FinalDeploymentElapsedHours:F1}h/{plan.FinalDeploymentRequiredHours:F1}h)"
			: string.Empty;
		_lblCrisisSubtitle.Text = revealedAll
			? $"真相已揭晓：《{plan.Title}》[{tierTag}]（{sourceTag}） | 总进度：{plan.SolvedStepCount}/{plan.TotalStepCount}"
			: $"本局隐藏危机方案 [{tierTag}]（{sourceTag} · 对观察者与 NPC 全程保密） | 攻克进度：{plan.SolvedStepCount}/{plan.TotalStepCount}{deployTag}";

		void AddCard(string text, Color border)
		{
			var card = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
			card.AddThemeStyleboxOverride("panel", new StyleBoxFlat
			{
				BgColor = new Color(0.06f, 0.10f, 0.18f, 0.95f),
				CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
				CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
				BorderColor = border,
				BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
				ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 10, ContentMarginBottom = 10
			});
			var l = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
			l.AddThemeFontSizeOverride("font_size", 13);
			card.AddChild(l);
			_crisisBodyBox.AddChild(card);
		}

		// 1. 阶段破解进度（未攻克步骤严守秘密，仅在突破或终局时揭晓！）
		var stepSb = new StringBuilder();
		stepSb.AppendLine("【🧩 灾前化解阶段进度（仅展示已突破环节，未突破环节保持迷雾）】");
		for (int i = 0; i < plan.Steps.Count; i++)
		{
			var s = plan.Steps[i];
			if (s.IsSolved || revealedAll)
			{
				string mark = s.IsSolved ? $"✅ 已攻克（由 {s.SolvedBySummary} 于 {s.SolvedAtSimHour:F1}h 完成）" : $"❌ 终局未攻克（进度 {s.ProgressPercent}%）";
				stepSb.AppendLine($"  • 第 {s.StepIndex} 步：【{s.GoalTitle}】— {mark}");
				stepSb.AppendLine($"      核心机制：{s.SecretMethodSummary}");
			}
			else
			{
				stepSb.AppendLine($"  • 第 {s.StepIndex} 步：🔒 未知难题（当前 AI 摸索进度：{s.ProgressPercent}%，待市民自主交流分析破解...）");
			}
		}
		AddCard(stepSb.ToString().TrimEnd(), new Color(1.0f, 0.80f, 0.36f, 0.72f));

		// 2. NPC 通过交流已经浮出水面的公开线索池
		var clueSb = new StringBuilder();
		clueSb.AppendLine($"【🔎 NPC 已通过交流公开的碎片线索（共 {plan.DiscoveredClues.Count} 条）】");
		if (plan.DiscoveredClues.Count == 0)
		{
			clueSb.AppendLine("  目前尚无线索被公开分享（初始碎片线索秘密掌握在城中少数专业 NPC 手中，等待他们主动交流或面对面碰头互通）。");
		}
		else
		{
			for (int i = 0; i < plan.DiscoveredClues.Count; i++)
				clueSb.AppendLine($"  {i + 1}. {plan.DiscoveredClues[i]}");
		}
		AddCard(clueSb.ToString().TrimEnd(), new Color(0.42f, 0.84f, 1.0f, 0.68f));

		// 3. NPC 自主尝试解谜的历史记录
		var attSb = new StringBuilder();
		attSb.AppendLine($"【🧪 AI 自主化解危机尝试记录（最近 {plan.AttemptHistory.Count} 次）】");
		if (plan.AttemptHistory.Count == 0)
		{
			attSb.AppendLine("  尚无 NPC 发起实质性破解尝试（大家可能还在各自逃生、囤粮或争斗）。");
		}
		else
		{
			for (int i = 0; i < plan.AttemptHistory.Count; i++)
			{
				var a = plan.AttemptHistory[i];
				string icon = a.StepCompleted ? "🌟突破" : (a.Advanced ? "📈进展" : "🔍受挫");
				attSb.AppendLine($"  • [{a.SimHour:F1}h] {icon} {a.NpcLabel}（第{a.StepIndex}步→{a.NewProgressPercent}%）：「{a.Approach}」 → {a.Feedback}");
			}
		}
		AddCard(attSb.ToString().TrimEnd(), new Color(0.54f, 0.94f, 0.72f, 0.65f));

		_crisisBackdrop.Visible = true;
	}

	private void OpenEndgameSummary()
	{
		if (_engine == null) return;
		var report = _engine.GenerateReport();
		bool averted = report.EndState == SimulationEndState.DisasterAvertedVictory;
		bool disasterWon = !averted && (report.EndState == SimulationEndState.DisasterVictory || report.Survivors == 0);

		if (averted)
		{
			_endgamePanelStyle.BorderColor = new Color(0.32f, 0.96f, 0.78f, 0.96f);
			_lblEndgameTitle.Text = "🌟 人类齐心奇迹 — 灾前成功化解危机！";
			_lblEndgameTitle.AddThemeColorOverride("font_color", new Color(0.45f, 0.98f, 0.80f));
			_lblEndgameSubtitle.Text = $"破解方案：《{report.CrisisPlanTitle}》({report.CrisisSolvedSteps}/{report.CrisisTotalSteps}) | 灾难：{report.DisasterSummary} | 存活 {report.Survivors}/{report.TotalPopulation} ({report.SurvivalRatePercent:F1}%) | 历时 {report.ElapsedSimHours:F1}h";
		}
		else if (disasterWon)
		{
			_endgamePanelStyle.BorderColor = new Color(1.0f, 0.28f, 0.26f, 0.95f);
			_lblEndgameTitle.Text = "☠️ 灾难一方获胜 — 人类社会彻底覆灭";
			_lblEndgameTitle.AddThemeColorOverride("font_color", new Color(1.0f, 0.42f, 0.40f));
			_lblEndgameSubtitle.Text = $"灾难组合：{report.DisasterSummary} | 世界种子 #{report.Seed} | 全城在 {report.ElapsedSimHours:F1} 模拟小时内无一生还";
		}
		else
		{
			_endgamePanelStyle.BorderColor = new Color(0.98f, 0.80f, 0.30f, 0.95f);
			_lblEndgameTitle.Text = "🏆 人类文明幸存 — 终局复盘与幸存者名录";
			_lblEndgameTitle.AddThemeColorOverride("font_color", new Color(1.0f, 0.88f, 0.42f));
			string winnerText = report.TopFactions.Count > 0 && (report.TopFactions[0].IsAlive || report.TopFactions[0].SurvivingFollowers > 0)
				? $" | 胜出势力：{report.TopFactions[0].Name}[{report.TopFactions[0].DoctrineTitle}]"
				: "";
			_lblEndgameSubtitle.Text = $"灾难：{report.DisasterSummary} | 种子 #{report.Seed} | 存活 {report.Survivors}/{report.TotalPopulation} ({report.SurvivalRatePercent:F1}%) | 历时 {report.ElapsedSimHours:F1}h{winnerText}";
		}

		if (_engine.LastArchiveOutcome is ArchiveSaveOutcome archOutcome)
		{
			string archBadge = archOutcome.Archived
				? $"\n📊 观察者上帝战报已记录：{archOutcome.Reason}（仅限玩家复盘，NPC 不可见；世界内资料馆现存 {_relicBank.CatalogedCount} 件真实传世遗物）"
				: $"\n📊 观察者战报：{archOutcome.Reason}（世界内资料馆现存 {_relicBank.CatalogedCount} 件真实传世遗物）";
			_lblEndgameSubtitle.Text += archBadge;
		}
		if (_engine.LastGenerationMetric is GenerationRunMetric gm)
		{
			int nextVet = _lineageStore.ActiveVeteranCount;
			int nextNew = Math.Max(0, GetSelectedPureAiPopulation() - nextVet);
			_lblEndgameSubtitle.Text += $"\n🧬 第{gm.GenerationNumber}轮传承完成：{nextVet} 名幸存老兵已封存记忆，下轮自动回归并补充 {nextNew} 名新人！（本轮最优：{gm.WinningMethodNote}）";
			if (_btnEndgameNextGen != null)
				_btnEndgameNextGen.Text = $"🧬 携 {nextVet} 老兵+{nextNew} 新人开启第 {gm.GenerationNumber + 1} 轮";
		}

		// 左侧：本局隐藏化解方案大揭秘 + 死因归因 + 交通 + 外交统计 + 发明战绩 + 性格存活对比
		var leftSb = new StringBuilder();
		if (report.CrisisSecretRevealLines.Count > 0)
		{
			leftSb.AppendLine($"【🧩 本局隐藏化解方案真相揭晓 ({report.CrisisSolvedSteps}/{report.CrisisTotalSteps})】");
			for (int i = 0; i < report.CrisisSecretRevealLines.Count; i++)
				leftSb.AppendLine(report.CrisisSecretRevealLines[i]);
			leftSb.AppendLine("");
		}
		if (report.SaboteurRevealLines.Count > 0)
		{
			leftSb.AppendLine("【🕵️ 暗流真相揭晓】");
			for (int i = 0; i < report.SaboteurRevealLines.Count; i++)
				leftSb.AppendLine(report.SaboteurRevealLines[i]);
			var detectives = _livePkEngine.BuildTopDetectives(_engine, _broadcastSuspectSlots);
			if (detectives.Count > 0)
			{
				leftSb.AppendLine("【🏆 本局慧眼神探榜 Top 5】");
				for (int i = 0; i < detectives.Count; i++)
				{
					var d = detectives[i];
					leftSb.AppendLine($"  #{i + 1} {d.MaskedNickname} — 锁定 #{d.SlotNumber}{d.TargetName}");
				}
			}
			leftSb.AppendLine("");
		}
		if (_engine.Torch.RequestedArchetype != ProtagonistArchetype.None)
		{
			string chainSummary = _contentGuard.SanitizeBroadcastText(_engine.Torch.BuildCompactChainSummary(_engine.Agents));
			if (!string.IsNullOrWhiteSpace(chainSummary))
				leftSb.AppendLine($"【🔥 本局火种传承链】{chainSummary}");
			if (_engine.Torch.FinalBiography is PovBiography finalBio)
			{
				leftSb.AppendLine($"【📜 弧光称号：{finalBio.ArcTitle}】");
				leftSb.AppendLine($"  • {finalBio.OpeningLine}");
				leftSb.AppendLine($"  • {finalBio.TurningLine}");
				leftSb.AppendLine($"  • {finalBio.EndingLine}");
			}
			string guessResult = _livePkEngine.ResolveDestinyWinner(_engine);
			if (!string.IsNullOrWhiteSpace(guessResult))
				leftSb.AppendLine($"【🎲 {guessResult}】");
		}
		leftSb.AppendLine($"【宏观与死因归因】北山高地:{report.SafeZoneSurvivors}人 · 🚁乘机脱离:{report.EscapedRegionSurvivors}人 · 掩体生还:{report.ShelteredSurvivors}人 | 峰值死锁路:{report.PeakRoadDeadlockPercent:F1}% | 弃车:{report.AbandonedVehicles}辆");
		string heliEnd = _engine.Helipad.Contributors.Count > 0
			? $"{_engine.Helipad.GetShortHudLabel()}（整备功臣：{string.Join("、", _engine.Helipad.Contributors.Take(4))}）"
			: _engine.Helipad.GetShortHudLabel();
		leftSb.AppendLine($"【城郊停机坪】{heliEnd}");
		leftSb.AppendLine($"【权谋与互助】结盟:{report.TotalAlliances} 陷害:{report.TotalSabotages} 叛逃:{report.TotalStarvationDefections} | ❤️互助救人:{report.TotalMutualAidSaves}次 | 🛠️工具:{report.TotalToolsCrafted}件(效{report.TotalToolSaves}次) | 🏗️掩体:{report.BuiltSheltersCount}座");
		if (report.NotableShelters.Count > 0)
		{
			leftSb.AppendLine("— 自建防空洞 / 抗灾庇护所 —");
			for (int i = 0; i < Math.Min(4, report.NotableShelters.Count); i++)
				leftSb.AppendLine($"  • {report.NotableShelters[i]}");
		}
		if (report.NotableInventions.Count > 0)
		{
			leftSb.AppendLine("— 代表性自发武器/工具发明 —");
			for (int i = 0; i < Math.Min(4, report.NotableInventions.Count); i++)
			{
				var inv = report.NotableInventions[i];
				leftSb.AppendLine($"  • 【{inv.Name}】({inv.GetPrimaryEffectTag()}) — {inv.CreatorOccupation} {inv.CreatorName}");
			}
		}
		leftSb.AppendLine("— 遇难死因统计 —");
		bool anyDeath = false;
		foreach (var kv in report.DeathsByCause)
		{
			if (kv.Key == DeathCause.None || kv.Value <= 0) continue;
			if (kv.Key == DeathCause.DynamicAnomaly && report.DynamicDeathsByLabel.Count > 0)
			{
				foreach (var dk in report.DynamicDeathsByLabel.OrderByDescending(x => x.Value))
				{
					anyDeath = true;
					leftSb.AppendLine($"  • {dk.Key}: {dk.Value} 人");
				}
				continue;
			}
			anyDeath = true;
			leftSb.AppendLine($"  • {SurvivalReport.GetDeathCauseLabel(kv.Key)}: {kv.Value} 人");
		}
		if (!anyDeath) leftSb.AppendLine("  • 奇迹零伤亡！");

		leftSb.AppendLine("— 性格象限存活率 —");
		foreach (var kv in report.TraitGroupSurvival)
		{
			float pct = kv.Value.Total > 0 ? kv.Value.Survivors * 100f / kv.Value.Total : 0f;
			leftSb.AppendLine($"  • {kv.Key}: {pct:F1}% ({kv.Value.Survivors}/{kv.Value.Total})");
		}
		_lblEndgameStatsLeft.Text = leftSb.ToString().TrimEnd();

		// 右侧：本世代文明火种留存 + KOL 势力最终胜负排行
		var rightSb = new StringBuilder();
		rightSb.AppendLine("【🕯️ 本世代文明火种留存（跨世代考古实体）】");
		if (_engine.LastRelicSettlement is RelicSettlementSummary relSum)
		{
			if (relSum.IsCivilizationGap)
			{
				rightSb.AppendLine("  ⚠️ 本世代未留下任何可读记录，文明出现断代！");
				if (relSum.DestroyedRemnantCount > 0)
					rightSb.AppendLine($"  （仅余 {relSum.DestroyedRemnantCount} 处彻底损毁的无字残骸，后世将无法读出真相）");
			}
			else if (relSum.TotalCreatedThisRun == 0)
			{
				rightSb.AppendLine("  本轮未有 NPC 停下逃生脚步进行物理留痕（幸存老兵口耳相传记忆仍将延续）。");
			}
			else
			{
				rightSb.AppendLine($"  共留痕 {relSum.TotalCreatedThisRun} 件：完整/入馆 {relSum.IntactOrCatalogedCount} · 半残缺 {relSum.PartialReadableCount} · 毁灭残骸 {relSum.DestroyedRemnantCount}");
				foreach (var rel in relSum.SettledRelics.Take(6))
				{
					string contentPreview = rel.IsReadable
						? $"「{(rel.RenderedMessage.Length > 42 ? rel.RenderedMessage[..42] + "…" : rel.RenderedMessage)}」"
						: $"（{rel.DestructionNote}）";
					rightSb.AppendLine($"  • [{rel.GetCarrierLabel()}·{rel.GetShortStatusTag()}] {rel.AuthorRole}{rel.AuthorName}: {contentPreview}");
				}
			}
		}
		else
		{
			rightSb.AppendLine("  未挂载遗物仓库。");
		}
		rightSb.AppendLine("");
		rightSb.AppendLine("【最终 KOL 势力胜负榜（以存活人数与余粮排序）】");
		if (report.TopFactions.Count == 0)
		{
			rightSb.AppendLine("  本局未形成有效 KOL 势力。");
		}
		else
		{
			int showFactions = Math.Min(12, report.TopFactions.Count);
			for (int i = 0; i < showFactions; i++)
			{
				var f = report.TopFactions[i];
				string rank = (i == 0 && !disasterWon && (f.IsAlive || f.SurvivingFollowers > 0)) ? "🏆胜出" : $"#{i + 1}";
				string roleMark = f.IsPlayerAppointed ? "★玩家册封 " : "";
				string status = f.IsAlive ? "领袖存活" : "领袖阵亡";
				string ally = !string.IsNullOrEmpty(f.AlliedKolName) ? $" 🤝盟友:{f.AlliedKolName}" : "";
				rightSb.AppendLine($"{rank} {roleMark}{f.Name}({f.Occupation})[{f.DoctrineTitle}] ({status})");
				rightSb.AppendLine($"    存活信徒: {f.SurvivingFollowers}人 | 剩余公粮: {f.RemainingSupplies:F0} | 陷害:{f.SabotageCount} 被算计:{f.BetrayedCount}{ally}");
			}
		}
		_lblEndgameFactionsRight.Text = rightSb.ToString().TrimEnd();

		// 清空并重建可滚动幸存者（或遇难者遗言）列表
		foreach (Node child in _endgameListBox.GetChildren())
			child.QueueFree();

		if (report.SurvivorProfiles.Count > 0)
		{
			int maxDisplay = Math.Min(150, report.SurvivorProfiles.Count);
			string moreNote = report.SurvivorProfiles.Count > maxDisplay
				? $"（共 {report.SurvivorProfiles.Count} 名幸存者，展示前 {maxDisplay} 名 · 点击任意条目飞镜头定位）"
				: $"（共 {report.SurvivorProfiles.Count} 名幸存者 · 点击任意条目飞镜头定位）";
			_lblEndgameListHeader.Text = $"👥 幸存者名录 {moreNote}";
			_lblEndgameListHeader.AddThemeColorOverride("font_color", new Color(0.56f, 0.95f, 0.76f));

			for (int i = 0; i < maxDisplay; i++)
			{
				var p = report.SurvivorProfiles[i];
				int npcId = p.Id;
				string loc = p.HasEscapedRegion
					? $"🚀逃离({p.EscapedDirectionLabel})"
					: p.InBuiltShelter
						? "🛡️自建掩体"
						: (p.InSafeZone ? "📍北山安全区" : "🏙️城区/野外");
				string roleTag = p.IsKol ? $"👑KOL·{p.Occupation}" : p.Occupation;
				string toolTag = !string.IsNullOrEmpty(p.EquippedToolName) ? $" · 🛠️{p.EquippedToolName}" : "";
				var itemBtn = new Button
				{
					Alignment = HorizontalAlignment.Left,
					ClipText = true,
					SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
					CustomMinimumSize = new Vector2(0, 28),
					Text = $" #{i + 1,-3} {p.Name} ({p.DemographicShortTag}) [{roleTag}] · {p.FactionLabel}{toolTag} | 血{p.Health * 100:F0}% · 粮{p.SuppliesDays:F1}天 · {loc} | {p.LastMemory}"
				};
				itemBtn.AddThemeFontSizeOverride("font_size", 13);
				if (p.IsKol)
					itemBtn.AddThemeColorOverride("font_color", new Color(1.0f, 0.88f, 0.45f));
				itemBtn.Pressed += () =>
				{
					_endgameBackdrop.Visible = false;
					FocusNpcById(npcId);
				};
				_endgameListBox.AddChild(itemBtn);
			}
		}
		else
		{
			_lblEndgameListHeader.Text = "🕯️ 无人生还 — 最终代表性遇难者临终回顾（点击可定位遇难地点）";
			_lblEndgameListHeader.AddThemeColorOverride("font_color", new Color(1.0f, 0.56f, 0.54f));

			for (int i = 0; i < report.FinalCasualties.Count; i++)
			{
				var p = report.FinalCasualties[i];
				int npcId = p.Id;
				var itemBtn = new Button
				{
					Alignment = HorizontalAlignment.Left,
					ClipText = true,
					SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
					CustomMinimumSize = new Vector2(0, 28),
					Text = $" ☠️ {p.Name} ({p.DemographicShortTag}) [{(p.IsKol ? $"KOL·{p.Occupation}" : p.Occupation)}] · {p.FactionLabel} | 死因:{SurvivalReport.GetDeathCauseLabel(p.CauseOfDeath)} | 临终:{p.LastMemory}"
				};
				itemBtn.AddThemeFontSizeOverride("font_size", 13);
				itemBtn.AddThemeColorOverride("font_color", new Color(0.95f, 0.72f, 0.72f));
				itemBtn.Pressed += () =>
				{
					_endgameBackdrop.Visible = false;
					FocusNpcById(npcId);
				};
				_endgameListBox.AddChild(itemBtn);
			}
		}

		_endgameBackdrop.Visible = true;
	}

	/// <summary>
	/// 纯观察者聚焦跟拍：仅移动并锁定观察镜头，绝不干涉该 NPC 的思考顺序或自主意志
	/// </summary>
	private void FocusNpcById(int npcId, float zoomDistance = MiniatureBattlefieldConfig.CloseupZoomMeters)
	{
		if (npcId < 0 || npcId >= _engine.Agents.Count) return;
		var target = _engine.Agents[npcId];
		_selectedNpcId = target.Id;
		_followSelectedNpc = true;
		float sy = WorldAndTrafficRenderer.SampleNpcFootY(target, _engine.Layout, _engine.NavGrid);
		_camera.FocusTarget = new Vector3(target.X, sy + 0.8f, target.Z);
		_camera.Distance = Mathf.Min(_camera.Distance, zoomDistance);
		_camera.UpdateTransform();
		RefreshHudText();
	}

	private static Theme BuildProHudTheme()
	{
		var theme = new Theme { DefaultFontSize = 13 };
		// 显式指定跨平台中文字体族，确保 Windows 与 macOS 单机包均清晰渲染中文与符号
		var uiFont = new SystemFont
		{
			FontNames = new[]
			{
				"PingFang SC",
				"Microsoft YaHei UI",
				"Hiragino Sans GB",
				"Noto Sans CJK SC",
				"Heiti SC",
				"Segoe UI",
				"Helvetica Neue",
				"Arial"
			},
			Antialiasing = TextServer.FontAntialiasing.Gray,
			MultichannelSignedDistanceField = false
		};
		theme.DefaultFont = uiFont;

		static StyleBoxFlat Box(Color bg, Color border, int radius = 7, int padX = 9, int padY = 4, int bw = 1) => new()
		{
			BgColor = bg,
			BorderColor = border,
			CornerRadiusTopLeft = radius, CornerRadiusTopRight = radius,
			CornerRadiusBottomLeft = radius, CornerRadiusBottomRight = radius,
			BorderWidthLeft = bw, BorderWidthRight = bw, BorderWidthTop = bw, BorderWidthBottom = bw,
			ContentMarginLeft = padX, ContentMarginRight = padX, ContentMarginTop = padY, ContentMarginBottom = padY
		};

		var btnNormal  = Box(new Color(0.09f, 0.14f, 0.23f, 0.90f), new Color(0.28f, 0.40f, 0.58f, 0.48f));
		var btnHover   = Box(new Color(0.13f, 0.20f, 0.33f, 0.96f), new Color(0.26f, 0.74f, 0.98f, 0.80f));
		var btnPressed = Box(new Color(0.06f, 0.10f, 0.18f, 0.98f), new Color(0.38f, 0.82f, 1.0f, 0.92f));
		var btnFocus   = Box(new Color(0.11f, 0.17f, 0.28f, 0.92f), new Color(0.24f, 0.74f, 0.98f, 0.72f));

		foreach (string typeName in new[] { "Button", "OptionButton" })
		{
			theme.SetStylebox("normal", typeName, btnNormal);
			theme.SetStylebox("hover", typeName, btnHover);
			theme.SetStylebox("pressed", typeName, btnPressed);
			theme.SetStylebox("focus", typeName, btnFocus);
			theme.SetColor("font_color", typeName, new Color(0.92f, 0.95f, 0.99f));
			theme.SetColor("font_hover_color", typeName, Colors.White);
			theme.SetColor("font_pressed_color", typeName, new Color(0.75f, 0.92f, 1.0f));
		}

		// 下拉弹出菜单统一深色磨砂圆角
		theme.SetStylebox("panel", "PopupMenu", Box(new Color(0.06f, 0.09f, 0.16f, 0.97f), new Color(0.30f, 0.46f, 0.68f, 0.65f), radius: 8, padX: 6, padY: 6));
		theme.SetStylebox("hover", "PopupMenu", Box(new Color(0.14f, 0.24f, 0.40f, 0.96f), new Color(0.28f, 0.76f, 0.98f, 0.75f), radius: 5, padX: 6, padY: 3));
		theme.SetColor("font_color", "PopupMenu", new Color(0.90f, 0.95f, 1.0f));
		theme.SetColor("font_hover_color", "PopupMenu", Colors.White);

		// 细腻半透明分隔线
		theme.SetStylebox("separator", "HSeparator", new StyleBoxLine { Color = new Color(0.32f, 0.45f, 0.64f, 0.34f), Thickness = 1 });
		theme.SetStylebox("separator", "VSeparator", new StyleBoxLine { Color = new Color(0.32f, 0.45f, 0.64f, 0.34f), Thickness = 1, Vertical = true });

		// 6px 极细圆角半透明滚动条，告别默认厚重灰条
		var sbTrack = new StyleBoxFlat { BgColor = new Color(0.05f, 0.08f, 0.14f, 0.35f), ContentMarginLeft = 3, ContentMarginRight = 3 };
		var sbGrab  = new StyleBoxFlat { BgColor = new Color(0.34f, 0.48f, 0.68f, 0.55f), CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4 };
		var sbHover = new StyleBoxFlat { BgColor = new Color(0.28f, 0.74f, 0.98f, 0.85f), CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4 };
		theme.SetStylebox("scroll", "VScrollBar", sbTrack);
		theme.SetStylebox("grabber", "VScrollBar", sbGrab);
		theme.SetStylebox("grabber_highlight", "VScrollBar", sbHover);
		theme.SetStylebox("grabber_pressed", "VScrollBar", sbHover);

		return theme;
	}

	private static PanelContainer CreateGlassPanel(Theme theme, float alpha = 0.88f, int padX = 10, int padY = 8, int radius = 10)
	{
		var panel = new PanelContainer { Theme = theme };
		panel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
		{
			BgColor = new Color(0.045f, 0.070f, 0.125f, alpha),
			BorderColor = new Color(0.32f, 0.48f, 0.68f, 0.42f),
			CornerRadiusTopLeft = radius, CornerRadiusTopRight = radius,
			CornerRadiusBottomLeft = radius, CornerRadiusBottomRight = radius,
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			ContentMarginLeft = padX, ContentMarginRight = padX, ContentMarginTop = padY, ContentMarginBottom = padY
		});
		return panel;
	}

	private static PanelContainer CreateBadgeContainer(Color bg, Color border)
	{
		var p = new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
		p.AddThemeStyleboxOverride("panel", new StyleBoxFlat
		{
			BgColor = bg,
			BorderColor = border,
			CornerRadiusTopLeft = 6, CornerRadiusTopRight = 6,
			CornerRadiusBottomLeft = 6, CornerRadiusBottomRight = 6,
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 3, ContentMarginBottom = 3
		});
		return p;
	}

	private static VBoxContainer CreateSubCard(Node parent, string? title, bool expandVertical = false)
	{
		var card = new PanelContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = expandVertical ? Control.SizeFlags.ExpandFill : Control.SizeFlags.ShrinkBegin
		};
		card.AddThemeStyleboxOverride("panel", new StyleBoxFlat
		{
			BgColor = new Color(0.075f, 0.115f, 0.195f, 0.88f),
			BorderColor = new Color(0.28f, 0.42f, 0.62f, 0.34f),
			CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8,
			CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8,
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			ContentMarginLeft = 8, ContentMarginRight = 8, ContentMarginTop = 7, ContentMarginBottom = 7
		});
		parent.AddChild(card);

		var box = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = expandVertical ? Control.SizeFlags.ExpandFill : Control.SizeFlags.ShrinkBegin
		};
		box.AddThemeConstantOverride("separation", 5);
		card.AddChild(box);

		if (!string.IsNullOrWhiteSpace(title))
		{
			var lbl = new Label { Text = title };
			lbl.AddThemeFontSizeOverride("font_size", 11);
			lbl.AddThemeColorOverride("font_color", new Color(0.56f, 0.72f, 0.90f));
			box.AddChild(lbl);
		}
		return box;
	}

	private static Button CreateCompactButton(string text, int fontSize = 12, Color? textColor = null)
	{
		var btn = new Button { Text = text };
		btn.AddThemeFontSizeOverride("font_size", fontSize);
		if (textColor.HasValue)
			btn.AddThemeColorOverride("font_color", textColor.Value);
		return btn;
	}

	private static void ApplyPrimaryCtaStyle(Button btn)
	{
		static StyleBoxFlat Cta(Color bg, Color border) => new()
		{
			BgColor = bg,
			BorderColor = border,
			CornerRadiusTopLeft = 7, CornerRadiusTopRight = 7,
			CornerRadiusBottomLeft = 7, CornerRadiusBottomRight = 7,
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 5, ContentMarginBottom = 5
		};
		btn.AddThemeStyleboxOverride("normal", Cta(new Color(0.14f, 0.38f, 0.86f, 0.96f), new Color(0.36f, 0.68f, 1.0f, 0.85f)));
		btn.AddThemeStyleboxOverride("hover", Cta(new Color(0.20f, 0.48f, 0.96f, 1.0f), new Color(0.54f, 0.82f, 1.0f, 1.0f)));
		btn.AddThemeStyleboxOverride("pressed", Cta(new Color(0.10f, 0.28f, 0.68f, 1.0f), new Color(0.38f, 0.72f, 1.0f, 0.95f)));
		btn.AddThemeColorOverride("font_color", Colors.White);
	}

	private static void ApplyDangerButtonStyle(Button btn, bool solid)
	{
		static StyleBoxFlat Style(Color bg, Color border, int padX, int padY) => new()
		{
			BgColor = bg,
			BorderColor = border,
			CornerRadiusTopLeft = 7, CornerRadiusTopRight = 7,
			CornerRadiusBottomLeft = 7, CornerRadiusBottomRight = 7,
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			ContentMarginLeft = padX, ContentMarginRight = padX, ContentMarginTop = padY, ContentMarginBottom = padY
		};
		if (solid)
		{
			btn.AddThemeStyleboxOverride("normal", Style(new Color(0.76f, 0.20f, 0.22f, 0.96f), new Color(0.98f, 0.48f, 0.48f, 0.90f), 12, 5));
			btn.AddThemeStyleboxOverride("hover", Style(new Color(0.88f, 0.26f, 0.28f, 1.0f), new Color(1.0f, 0.64f, 0.64f, 1.0f), 12, 5));
			btn.AddThemeStyleboxOverride("pressed", Style(new Color(0.60f, 0.14f, 0.16f, 1.0f), new Color(0.92f, 0.40f, 0.40f, 0.95f), 12, 5));
			btn.AddThemeColorOverride("font_color", Colors.White);
		}
		else
		{
			btn.AddThemeStyleboxOverride("normal", Style(new Color(0.26f, 0.09f, 0.10f, 0.88f), new Color(0.86f, 0.34f, 0.34f, 0.65f), 8, 3));
			btn.AddThemeStyleboxOverride("hover", Style(new Color(0.46f, 0.13f, 0.15f, 0.96f), new Color(1.0f, 0.50f, 0.50f, 0.95f), 8, 3));
			btn.AddThemeStyleboxOverride("pressed", Style(new Color(0.32f, 0.09f, 0.10f, 1.0f), new Color(0.94f, 0.40f, 0.40f, 0.90f), 8, 3));
			btn.AddThemeColorOverride("font_color", new Color(1.0f, 0.78f, 0.78f));
		}
	}

	private static void UpdateDrawerToggleStyle(Button btn, bool active)
	{
		if (btn == null) return;
		btn.AddThemeColorOverride("font_color", active ? new Color(0.45f, 0.86f, 1.0f) : new Color(0.62f, 0.70f, 0.82f));
	}

	private static (ProgressBar Bar, Label ValueLabel) BuildStatMeter(Node parent, string label, Color fillColor)
	{
		var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		row.AddThemeConstantOverride("separation", 6);
		parent.AddChild(row);

		var nameLbl = new Label { Text = label, CustomMinimumSize = new Vector2(30, 0) };
		nameLbl.AddThemeFontSizeOverride("font_size", 11);
		nameLbl.AddThemeColorOverride("font_color", new Color(0.66f, 0.76f, 0.88f));
		row.AddChild(nameLbl);

		var bar = new ProgressBar
		{
			MinValue = 0, MaxValue = 100, Value = 100,
			ShowPercentage = false,
			CustomMinimumSize = new Vector2(0, 7),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ShrinkCenter
		};
		bar.AddThemeStyleboxOverride("background", new StyleBoxFlat
		{
			BgColor = new Color(0.05f, 0.08f, 0.14f, 0.92f),
			CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4,
			CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4
		});
		bar.AddThemeStyleboxOverride("fill", new StyleBoxFlat
		{
			BgColor = fillColor,
			CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4,
			CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4
		});
		row.AddChild(bar);

		var valLbl = new Label
		{
			Text = "100%",
			HorizontalAlignment = HorizontalAlignment.Right,
			CustomMinimumSize = new Vector2(44, 0)
		};
		valLbl.AddThemeFontSizeOverride("font_size", 11);
		valLbl.AddThemeColorOverride("font_color", new Color(0.88f, 0.93f, 0.98f));
		row.AddChild(valLbl);

		return (bar, valLbl);
	}

	private void SyncLeftDrawerHeight()
	{
		if (_leftDrawerScroll == null || _leftDrawerContent == null || !_leftDrawerPanel.Visible) return;
		float viewH = GetViewport().GetVisibleRect().Size.Y / MathF.Max(0.5f, _uiScaleFactor);
		float maxScrollH = MathF.Max(140f, viewH - 118f);
		float contentH = _leftDrawerContent.GetCombinedMinimumSize().Y + 6f;
		float targetH = MathF.Min(contentH, maxScrollH);
		if (MathF.Abs(_leftDrawerScroll.CustomMinimumSize.Y - targetH) > 2f)
			_leftDrawerScroll.CustomMinimumSize = new Vector2(0f, targetH);
	}

	private static string EscapeBbcode(string text) =>
		string.IsNullOrEmpty(text) ? string.Empty : text.Replace("[", "[lb]");

	private void RefreshHudText()
	{
		if (_engine == null) return;
		SyncLeftDrawerHeight();

		int alive = _engine.Agents.Count(a => a.IsAlive);
		int awakened = _engine.Agents.Count(a => a.AiDecisionCount > 0);
		string tStr = _engine.RemainingCountdownHours >= 0
			? $"T-{_engine.RemainingCountdownHours:F1}h"
			: $"T+{MathF.Abs(_engine.RemainingCountdownHours):F1}h";

		string genTag = _engine.StartingVeteranCount > 0
			? $"第{_engine.GenerationNumber}轮(老兵{_engine.StartingVeteranCount}/新{_engine.StartingNewcomerCount})"
			: $"第{_engine.GenerationNumber}轮";
		string covTag = _engine.Disasters.Count > 0 && !_activeDisasterTitle.StartsWith("🤖AI构筑")
			? $" · {_engine.GetDisasterCoverageSummary()}"
			: string.Empty;

		string fullDisasterText = $"🔭 {genTag} · {_activeDisasterTitle}{covTag}";
		_lblTopDisaster.Text = fullDisasterText;
		_lblTopDisaster.TooltipText = fullDisasterText;

		_lblTopTimer.Text = tStr;
		_lblTopTimer.AddThemeColorOverride("font_color",
			_engine.RemainingCountdownHours <= 0f ? new Color(1.0f, 0.48f, 0.44f) : new Color(1.0f, 0.86f, 0.48f));
		int opShelters = _engine.BuiltShelters.Count(s => s.IsOperational);
		string shelterMetric = opShelters > 0 ? $" · 掩体 {opShelters}" : string.Empty;
		string heliMetric = $" · {_engine.Helipad.GetShortHudLabel()}";
		_lblTopMetrics.Text = $"存活 {alive}/{_engine.Agents.Count} · 觉醒 {awakened} · 进馆 {_engine.ArchiveStudiesThisRun}{shelterMetric}{heliMetric} · 弃车 {_engine.Roads.TotalAbandonedVehicles}";

		if (_btnOpenLibrary != null)
			_btnOpenLibrary.Text = $"📚 资料馆({_archiveLibrary.Count})";
		if (_btnOpenEvolution != null)
			_btnOpenEvolution.Text = $"🧬 演化({_lineageStore.CompletedGenerations}轮)";
		if (_btnOpenCrisis != null)
		{
			var cp = _engine.CrisisPlan;
			_btnOpenCrisis.Text = cp != null ? $"🧩 线索({cp.SolvedStepCount}/{cp.TotalStepCount})" : "🧩 线索(生成中)";
		}
		string quotaTag = _engine.UseThoughtQuotaClock && _engine.PreDisasterThoughtBudget > 0
			? $" · 配额:{_engine.PreDisasterThoughtsCompleted}/{_engine.PreDisasterThoughtBudget}"
			: string.Empty;
		string stockTag = _engine.SupermarketInitialStockDays > 0f
			? $" · 超市粮:{_engine.SupermarketStockDays:F0}"
			: string.Empty;
		_lblLlmStats.Text = $"{_llmScheduler.StatusSummary}\n在途: {_llmScheduler.Gate.InFlightCount} · 队列: {_llmScheduler.Gate.PendingCount}{quotaTag}{stockTag}";

		if (_saboteurRevealBox != null)
		{
			bool revealOn = _chkObserverRevealSaboteur != null && _chkObserverRevealSaboteur.ButtonPressed;
			bool prevVis = _saboteurRevealBox.Visible;
			_saboteurRevealBox.Visible = revealOn;
			if (revealOn)
			{
				int sSlot = 0;
				for (int i = 0; i < _engine.Agents.Count && sSlot < MaxSaboteurUiSlots; i++)
				{
					var sa = _engine.Agents[i];
					if (!sa.IsSaboteur) continue;
					_saboteurRevealNpcIds[sSlot] = sa.Id;
					string shortMotive = sa.HiddenMotive switch
					{
						SaboteurMotive.DoomsdayAcceleration => "加速派",
						SaboteurMotive.SelfishMonopoly => "独占派",
						SaboteurMotive.ParanoidDenier => "否认派",
						_ => "暗流"
					};
					string stateTag = !sa.IsAlive ? "☠️亡"
						: sa.HasEscapedRegion ? "🚁逃"
						: sa.IsExposedOrExpelled ? "🚫逐"
						: sa.ParanoidAwakenedAfterBurst ? "💡停手"
						: $"破{sa.SabotageActionsExecuted}·{sa.SuspicionScore}/3票";
					var sb = _saboteurRevealButtons[sSlot];
					sb.Text = $"🕵️ {sa.Name}({sa.Occupation})·{shortMotive}·{stateTag}";
					sb.Visible = true;
					sSlot++;
				}
				for (int j = sSlot; j < MaxSaboteurUiSlots; j++)
				{
					_saboteurRevealNpcIds[j] = -1;
					_saboteurRevealButtons[j].Visible = false;
				}
				_lblSaboteurRevealHint.Visible = sSlot == 0;
				if (sSlot == 0)
				{
					_lblSaboteurRevealHint.Text = _optSaboteurMode?.Selected > 0
						? "当前局无内奸：请点下方「应用配置并开新局」生效"
						: "当前为纯净协作局（0 名内奸）";
				}
				if (!prevVis) SyncLeftDrawerHeight();
			}
			else if (prevVis)
			{
				SyncLeftDrawerHeight();
			}
		}

		var topKols = KolSystem.GetTopKols(_engine.Agents, maxCount: _kolRankButtons.Length);
		int totalKols = _engine.Agents.Count(a => a.IsAlive && a.IsKol);
		int totalFollowers = _engine.Agents.Count(a => a.IsAlive && a.FollowingKolId != null);
		int candCount = KolSystem.GetActiveCandidates(_engine.Agents, maxCount: 10).Count;
		string candTag = candCount > 0 ? $" · 推举:{candCount}" : string.Empty;
		_lblKolHeader.Text = $"👑 KOL共决榜  活:{totalKols}/{_engine.Kols.MaxKols}{candTag} · 徒:{totalFollowers} · 盟:{_engine.Kols.TotalAlliancesFormed} · 器:{_engine.Kols.TotalToolsCrafted}";

		// 智能空态折叠：0 KOL 时仅占 1 行优雅说明，绝不留 114px 黑洞！有 KOL 时按人数动态匹配高度！
		bool hasKols = topKols.Count > 0;
		_lblKolEmptyHint.Visible = !hasKols;
		_kolScroll.Visible = hasKols;
		if (!hasKols)
		{
			_lblKolEmptyHint.Text = candCount > 0
				? $"当前有 {candCount} 位同伴发起倡议/获推举，等待交互响应共识..."
				: "尚无正式 KOL（市民正自由交互推举或单打独斗）";
		}
		else
		{
			float desiredKolH = MathF.Min(156f, topKols.Count * 28f + 4f);
			if (MathF.Abs(_kolScroll.CustomMinimumSize.Y - desiredKolH) > 1f)
				_kolScroll.CustomMinimumSize = new Vector2(0f, desiredKolH);
		}

		for (int i = 0; i < _kolRankButtons.Length; i++)
		{
			var btn = _kolRankButtons[i];
			if (i < topKols.Count)
			{
				var k = topKols[i];
				_kolRankNpcIds[i] = k.Id;
				string badge = k.IsPlayerAppointedKol ? "👑" : $"#{i + 1}";
				string supplyTag = k.FactionSupplies < 3.0f ? "⚠️缺粮" : $"粮{k.FactionSupplies:F0}";
				string allyTag = k.AlliedKolId.HasValue ? " 🤝" : "";
				btn.Text = $" {badge} {k.Name}({k.Occupation})[{KolSystem.GetKolDoctrineTitle(k)}] {k.FollowerCount}人·{supplyTag}{allyTag}";
				Color txtCol = k.IsPlayerAppointedKol
					? new Color(0.90f, 0.68f, 1.0f)
					: k.Ideology switch
					{
						KolIdeology.OrderlyEvacuation => new Color(0.55f, 0.90f, 1.0f),
						KolIdeology.FortifyAndHoard   => new Color(1.0f, 0.84f, 0.45f),
						KolIdeology.Denialist         => new Color(0.92f, 0.95f, 1.0f),
						KolIdeology.AnarchistLooter   => new Color(1.0f, 0.52f, 0.56f),
						_                             => Colors.White
					};
				btn.AddThemeColorOverride("font_color", txtCol);
				btn.Visible = true;
			}
			else
			{
				_kolRankNpcIds[i] = -1;
				btn.Visible = false;
			}
		}

		if (_selectedNpcId >= 0 && _selectedNpcId < _engine.Agents.Count)
		{
			var n = _engine.Agents[_selectedNpcId];
			string vetBadge = n.SurvivedGenerations > 0
				? $"🏅第{n.SurvivedGenerations + 1}世老兵"
				: "🌱本轮新人";
			string followTag = _followSelectedNpc ? " · 🎯跟拍中" : string.Empty;
			string genderIcon = n.Gender == NpcGender.Female ? "♀" : "♂";
			string locStatus = n.HasEscapedRegion
				? $"🚀逃离({n.EscapedDirectionLabel})"
				: n.ShelteredInId.HasValue
					? "🛡️自建掩体内"
					: (n.InSafeZone ? "📍北山安全区" : "🏙️城区/途中");
			_lblNpcHeader.Text = $"{n.Name} ({genderIcon}{n.Age}岁·{n.GetBuildLabel()}) · {n.Occupation}";
			_lblNpcSubHeader.Text = $"{vetBadge} · {n.GetAgeGroupLabel()} · {locStatus} · {(n.IsAlive ? n.CurrentAction.ToString() : $"☠️{SurvivalReport.GetAgentDeathCauseLabel(n)}")}{followTag}";

			// 更新 3 条可视化状态条（生命 / 口粮 / 恐慌）
			_barNpcHp.Value = Math.Clamp(n.Health * 100f, 0f, 100f);
			_lblNpcHpVal.Text = $"{n.Health * 100f:F0}%";
			_barNpcFood.Value = Math.Clamp(n.SuppliesDays / 5.0f * 100f, 0f, 100f);
			_lblNpcFoodVal.Text = n.SuppliesDays < 0.7f ? $"{n.SuppliesDays:F1}天!" : $"{n.SuppliesDays:F1}天";
			_barNpcPanic.Value = Math.Clamp(n.Panic * 100f, 0f, 100f);
			_lblNpcPanicVal.Text = $"{n.Panic * 100f:F0}%";

			// 使用 BBCode 清晰分层分色展示完整档案（高对比易扫读，零密麻视觉疲劳）
			var bb = new StringBuilder(512);
			string resColor = n.PhysicalResistance >= 1.10f ? "#6EE7B7" : (n.PhysicalResistance <= 0.88f ? "#FDBA74" : "#CBD5E1");
			bb.AppendLine($"[color=#A5B4FC]🧬 体质与抗性：[/color][color={resColor}]移速{n.MoveSpeedMultiplier * 100:F0}% · 抗灾{n.PhysicalResistance * 100:F0}% · 力量{n.PhysicalStrength * 100:F0}% · 耗粮{n.FoodConsumptionMultiplier * 100:F0}%[/color]");
			if (n.HasEscapedRegion)
				bb.AppendLine($"[color=#34D399]🚁 已乘机脱离受灾城市：{EscapeBbcode(n.EscapedDirectionLabel)}[/color]");
			else if (n.IsBoardedEvacAircraft)
				bb.AppendLine($"[color=#38BDF8]🚁 已登机就位：城郊停机坪应急直升机（机位 {_engine.Helipad.BoardedNpcIds.Count}/{_engine.Helipad.Capacity} · 油{_engine.Helipad.FuelPercent:F0}%），等待起飞[/color]");
			else if (n.ShelteredInId is int shId && shId >= 0 && shId < _engine.BuiltShelters.Count && _engine.BuiltShelters[shId].IsOperational)
			{
				var sh = _engine.BuiltShelters[shId];
				bb.AppendLine($"[color=#34D399]🛡️ 庇护于【{EscapeBbcode(sh.Name)}】[/color][color=#CBD5E1]({EscapeBbcode(sh.GetKindLabel())} · 耐久{sh.Integrity * 100:F0}% · 储粮{sh.StoredFoodDays:F1}天 · {sh.OccupantCount}/{sh.Capacity}人)[/color]");
			}
			if (n.HasAnyDistress)
				bb.AppendLine($"[color=#FCA5A5]🚨 危急困境：{EscapeBbcode(n.GetCompactDistressTag())}[/color]");
			if (n.IsExposedOrExpelled)
				bb.AppendLine("[color=#F87171]🚫 已被社区公决驱逐（逐出阵营·禁入地堡与停机坪）[/color]");
			else if (n.SuspicionScore > 0)
				bb.AppendLine($"[color=#FBBF24]⚠️ 遭公开质询：当前累积嫌疑 {n.SuspicionScore}/{SaboteurHelper.ExpulsionVoteThreshold} 票[/color]");
			if (_chkObserverRevealSaboteur != null && _chkObserverRevealSaboteur.ButtonPressed && n.IsSaboteur)
			{
				string awakeTag = n.ParanoidAwakenedAfterBurst ? " · 已灾爆觉醒停手" : "";
				bb.AppendLine($"[color=#FB7185]👁️ [上帝透视] 隐藏破坏者 · {EscapeBbcode(SaboteurHelper.GetMotiveLabel(n.HiddenMotive))}（已破坏{n.SabotageActionsExecuted}次 · 被目击{n.SabotageActionsWitnessed}次{awakeTag}）[/color]");
			}
			if (n.TimesHelpedOthers > 0 || n.TimesRescued > 0)
				bb.AppendLine($"[color=#6EE7B7]❤️ 互助记录：施救同伴 {n.TimesHelpedOthers} 次 · 获救 {n.TimesRescued} 次[/color]");

			string personaTxt = !string.IsNullOrWhiteSpace(n.PersonaBio)
				? EscapeBbcode(n.PersonaBio)
				: (n.AiDecisionCount > 0
					? "已独立觉醒（按自身性格与实时灾情自主推演决策）"
					: "等待 AI 大脑首次流式唤醒...");
			bb.AppendLine($"[color=#7DD3FC]🧠 独立人格[/color] [color=#94A3B8](思考{n.AiDecisionCount}次 · 确信{n.DisasterConfidence * 100:F0}%)[/color]");
			bb.AppendLine($"{personaTxt}");

			// 阵营与交互推举态
			if (n.IsKol)
			{
				string allyStr = n.AlliedKolId is int aid && aid >= 0 && aid < _engine.Agents.Count ? EscapeBbcode(_engine.Agents[aid].Name) : "无";
				bb.AppendLine($"\n[color=#FCD34D]👑 KOL · {EscapeBbcode(KolSystem.GetKolDoctrineTitle(n))}[/color] [color=#CBD5E1](追随{n.FollowerCount}人 · 公粮{n.FactionSupplies:F1} · 盟:{allyStr})[/color]");
				bb.AppendLine($"[color=#FEF08A]「{EscapeBbcode(n.KolManifesto)}」[/color]");
			}
			else if (n.FollowingKolId is int kid && kid >= 0 && kid < _engine.Agents.Count)
			{
				bb.AppendLine($"\n[color=#6EE7B7]🚩 追随阵营：[/color]{EscapeBbcode(_engine.Agents[kid].Name)} [{EscapeBbcode(KolSystem.GetKolDoctrineTitle(_engine.Agents[kid]))}]");
			}
			else
			{
				bb.AppendLine("\n[color=#94A3B8]🚶 独立求生者（单打独斗，未入派）[/color]");
				if (!string.IsNullOrWhiteSpace(n.ProposedInitiativeTitle))
					bb.AppendLine($"[color=#FDE68A]📣 发起倡议【{EscapeBbcode(n.ProposedInitiativeTitle)}】(待同伴响应·{n.EndorserNpcIds.Count}票)[/color]");
				else if (n.EndorserNpcIds.Count > 0)
					bb.AppendLine($"[color=#6EE7B7]🙋 已获同伴推举：{n.EndorserNpcIds.Count} 票（达2票共识成KOL）[/color]");
			}

			// 装备 / 载具 / 心得 / 资料馆 / 线索 / 前世记忆（按需展示，无则隐藏保持清爽！）
			if (n.EquippedTool != null)
				bb.AppendLine($"[color=#67E8F9]🛠️ 装备：[/color]【{EscapeBbcode(n.EquippedTool.Name)}】{EscapeBbcode(n.EquippedTool.GetPrimaryEffectTag())} 耐久{n.EquippedTool.Durability * 100:F0}%");

			if (n.VehicleId is int vid && vid >= 0 && vid < _engine.Vehicles.Count)
			{
				var v = _engine.Vehicles[vid];
				string destTag = !string.IsNullOrWhiteSpace(v.DestinationLabel) ? $" → {EscapeBbcode(v.DestinationLabel)}" : string.Empty;
				string roleTag = v.PassengerIds.Count > 0 && v.PassengerIds[0] == n.Id ? "驾车" : "乘车";
				bb.AppendLine($"[color=#93C5FD]🚗 {roleTag}：[/color]{EscapeBbcode(v.ModelDisplayName)}({v.PassengerIds.Count}/{v.Capacity}人){destTag} · 油{v.FuelRatio * 100:F0}% · {v.CurrentSpeedMps:F1}m/s");
			}

			if (n.PersonalInsights.Count > 0)
			{
				string teachTag = n.TimesTaughtOthers > 0 ? $" · 🎓已传授{n.TimesTaughtOthers}次" : string.Empty;
				bb.AppendLine($"\n[color=#FDE047]💡 个人学习心得 ({n.PersonalInsights.Count}/2{teachTag})[/color]");
				for (int ins = 0; ins < n.PersonalInsights.Count; ins++)
					bb.AppendLine($"[color=#FEF08A]▪[/color]{EscapeBbcode(n.PersonalInsights[ins])}");
			}
			else if (n.HasStudiedArchive)
			{
				string studyBadge = !string.IsNullOrWhiteSpace(n.StudiedArchiveCode) ? $"[{n.StudiedArchiveCode}] " : string.Empty;
				string digestTag = !string.IsNullOrWhiteSpace(n.PendingArchiveDigestText) ? " (⏳消化中)" : string.Empty;
				bb.AppendLine($"[color=#7DD3FC]📚 选读：[/color]{EscapeBbcode(studyBadge)}《{EscapeBbcode(n.StudiedArchiveTitle)}》{digestTag}");
			}

			if (n.KnownClues.Count > 0)
				bb.AppendLine($"[color=#FBBF24]🔎 保密线索：[/color]{n.KnownClues.Count} 条 (贡献化解:{n.CrisisContributionsCount}次)");

			if (n.VeteranLessons.Count > 0)
				bb.AppendLine($"[color=#C4B5FD]🧬 前世记忆：[/color]{EscapeBbcode(n.VeteranLessons[0])}");

			// AI 实时独立决策区
			var dir = n.ActiveDirective;
			string routeDesc = n.MovePlan != null
				? n.MovePlan.DescribeShort(_engine.Agents)
				: (!string.IsNullOrWhiteSpace(n.AiTargetIntent) ? n.AiTargetIntent : "自主巡游");

			if (_streamingNpcId == n.Id)
			{
				bb.AppendLine("\n[color=#C084FC]⚡ 正在流式独立思考中...[/color]");
				bb.AppendLine($"[color=#E9D5FF]💭 {EscapeBbcode(_streamingMonologue.Length > 0 ? _streamingMonologue + "▍" : "正在分析路线与策略▍")}[/color]");
				if (_streamingSpeech.Length > 0)
					bb.AppendLine($"💬 「{EscapeBbcode(_streamingSpeech)}▍」");
			}
			else if (dir != null)
			{
				bb.AppendLine("\n[color=#38BDF8]⚡ AI 最近独立决策[/color]");
				if (!string.IsNullOrEmpty(dir.SpeechBubble))
					bb.AppendLine($"💬 「{EscapeBbcode(dir.SpeechBubble)}」");
				if (!string.IsNullOrEmpty(dir.InnerMonologue))
					bb.AppendLine($"[color=#CBD5E1]💭 {EscapeBbcode(dir.InnerMonologue)}[/color]");
				bb.AppendLine($"[color=#94A3B8]🧭 路线：{EscapeBbcode(routeDesc)}[/color]");
			}

			// 近期记忆时间线
			bb.AppendLine("\n[color=#94A3B8]── 近期记忆 ──[/color]");
			if (n.Memories.Count > 0)
			{
				foreach (var m in n.Memories.Take(6))
					bb.AppendLine($"[color=#64748B][{m.SimHour:F1}h][/color] {EscapeBbcode(m.Summary)}");
			}
			else
			{
				bb.AppendLine("[color=#64748B]· 暂无重大记忆[/color]");
			}

			_rtNpcDetail.Text = bb.ToString().TrimEnd();
		}
	}
}
