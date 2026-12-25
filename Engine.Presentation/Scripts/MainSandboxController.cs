using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Core.LLMBridge;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Analytics;
using Core.Simulation.BeliefSystem;
using Core.Simulation.Config;
using Core.Simulation.Crises;
using Core.Simulation.Disasters;
using Engine.Presentation.Camera;
using Engine.Presentation.Crowd;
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
	private SpeechBubblePool _bubblePool = null!;

	private SimulationEngine _engine = null!;
	private LLMScheduler _llmScheduler = null!;
	private DisasterArchiveLibrary _archiveLibrary = null!;
	private CivilizationRelicBank _relicBank = null!;
	private SurvivorLineageStore _lineageStore = null!;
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
	private OptionButton _optScale = null!;
	private OptionButton _optMaxKols = null!;
	private OptionButton _optLlmTrack = null!;
	private OptionButton _optLlmRateLimit = null!;
	private bool _userSetRateLimitManually;
	private float _uiScaleFactor = 1.0f;
	private Button _btnPause = null!;
	private Button _btnSpeed = null!;
	private Button _btnUiScale = null!;
	private Button _btnOpenLibrary = null!;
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
		_camera = GetNode<GodCameraController>("GodCamera");
		_worldRenderer = GetNode<WorldAndTrafficRenderer>("WorldAndTraffic");
		_crowdRenderer = GetNode<CrowdMultiMeshRenderer>("CrowdRenderer");
		_camera.OnGroundClicked += HandleGroundClick;
		_camera.OnManualPanStarted += () => _followSelectedNpc = false;

		EnableAtmosphericGlow();
		_worldRenderer.BindSceneAtmosphere(
			GetNodeOrNull<WorldEnvironment>("WorldEnvironment"),
			GetNodeOrNull<DirectionalLight3D>("SunLight"),
			_camera);

		// 跨局持久化「城市抗灾资料馆」与「幸存者代际传承仓库」：
		// - Windows 独立发布版存放在 exe 同级目录（绿色便携）；
		// - macOS 独立 .app 受 App Translocation 只读沙盒保护，存入标准可写 UserDataDir；
		// - 编辑器态存放在项目根目录旁。
		string dataDir = OS.HasFeature("standalone")
			? (OS.HasFeature("macos") ? OS.GetUserDataDir() : OS.GetExecutablePath().GetBaseDir())
			: ProjectSettings.GlobalizePath("res://..");
		_archiveLibrary = DisasterArchiveLibrary.LoadOrCreate(System.IO.Path.Combine(dataDir, "DisasterArchiveLibrary.json"));
		_relicBank = CivilizationRelicBank.LoadOrCreate(System.IO.Path.Combine(dataDir, "CivilizationRelicBank.json"));
		_lineageStore = SurvivorLineageStore.LoadOrCreate(System.IO.Path.Combine(dataDir, "SurvivorLineage.json"));

		// 可配置本地并发推理（读取环境变量 LLM_MAX_PARALLEL，范围 1~4；本地 8GB 显存 Strata/Ollama 默认 1 并发 + 静态前缀缓存吞吐最优且零排队延迟）
		int maxParallel = 1;
		string? envParallel = System.Environment.GetEnvironmentVariable("LLM_MAX_PARALLEL");
		if (!string.IsNullOrWhiteSpace(envParallel) && int.TryParse(envParallel.Trim(), out int parsedPar))
			maxParallel = Mathf.Clamp(parsedPar, 1, 4);

		double initIntervalSec = 0.0;
		string? envInterval = System.Environment.GetEnvironmentVariable("LLM_MIN_INTERVAL_SEC");
		if (!string.IsNullOrWhiteSpace(envInterval) && double.TryParse(envInterval.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedIntv))
			initIntervalSec = Math.Clamp(parsedIntv, 0.0, 60.0);

		_llmScheduler = new LLMScheduler(gateOptions: new TriggerGateOptions
		{
			MinBatchSize = 1,
			MaxBatchSize = 1, // 严格 1 人 1 次真 SSE 流式调用：彻底告别批量调用与批量涌现，单人丝滑逐字输出！
			MaxBatchWaitSeconds = 0.2,
			MaxInFlightRequests = maxParallel,
			MaxRequestsPerSecond = Math.Max(3, maxParallel * 2),
			MinIntervalBetweenRequestsSeconds = initIntervalSec,
			CooldownP0Seconds = 3.0,
			CooldownP1Seconds = 10.0,
			CooldownP2Seconds = 14.0
		})
		{
			EnableVision = false,
			UseStreamingSingleMode = true,
			AutoGenerateCrisisPlan = true,
			RequirePeerConsensusForKol = true
		};
		_llmScheduler.OnSpeechGenerated += HandleNpcSpeech;
		_llmScheduler.OnStreamThinkingUpdated += HandleStreamThinkingUpdate;
		_llmScheduler.OnDynamicDisasterInstalled += HandleDynamicDisasterInstalled;

		BuildOverlayHud();
		StartNewSimulation(GetSelectedPureAiPopulation(), disasterIdx: 0);
	}

	/// <summary>
	/// 开启柔和 HDR 辉光（Glow/Bloom），让火焰炽芯、爆炸闪光、火星与外星轨道光柱呈现电影级光晕，普通建筑不发糊
	/// </summary>
	private void EnableAtmosphericGlow()
	{
		var worldEnv = GetNodeOrNull<WorldEnvironment>("WorldEnvironment");
		if (worldEnv?.Environment == null) return;
		var env = worldEnv.Environment;
		env.GlowEnabled = true;
		env.GlowIntensity = 0.75f;
		env.GlowStrength = 0.90f;
		env.GlowBloom = 0.18f;
		env.GlowHdrThreshold = 1.05f;
		env.GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Additive;
	}

	public override void _ExitTree()
	{
		_llmScheduler?.Dispose();
	}

	public override void _Input(InputEvent @event)
	{
		// 危机/演化/资料馆/终局弹窗打开时支持按 ESC 一键关闭
		if (@event is InputEventKey key && key.Pressed && !key.Echo && key.Keycode == Key.Escape)
		{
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

	public override void _Process(double delta)
	{
		float dt = Mathf.Min((float)delta, 0.05f);

		if (!_paused && !_engine.IsCompleted)
		{
			// 纯 AI 真实大模型模式下采用 32s=1h 的舒缓时钟（绝不加任何脚本托管），
			// 且灾前若尚有未觉醒灵魂、或仍有高优情报/二次综合推演排队积压，柔和放缓步进至 0.55x，确保全城 50 人在灾前既能完成觉醒又能二次研判线索与推举！
			bool realPureAi = _engine.Config.PureAiMode && _llmScheduler.Mode != LLMRunMode.DemoMock;
			float hoursPerSec = realPureAi ? SimulationEngine.PureAiSimHoursPerSec : SimulationEngine.DefaultSimHoursPerSec;
			float paceScale = 1.0f;
			if (realPureAi && _engine.RemainingCountdownHours > 0f && _llmScheduler.Gate.InFlightCount > 0)
			{
				bool needGentlePace = _llmScheduler.Gate.PendingCount >= 2;
				if (!needGentlePace)
				{
					var agents = _engine.Agents;
					for (int i = 0; i < agents.Count; i++)
					{
						if (agents[i].IsAlive && (agents[i].AiDecisionCount == 0 || (agents[i].KnownClues.Count >= 2 && agents[i].KnownClues.Count - agents[i].LastThoughtClueCount >= 2)))
						{
							needGentlePace = true;
							break;
						}
					}
				}
				if (needGentlePace) paceScale = 0.55f;
			}

			_simAccum += dt * _speedMultiplier * paceScale;
			const float fixedStep = 1f / 20f;
			int maxSubSteps = 24;
			while (_simAccum >= fixedStep && maxSubSteps-- > 0 && !_engine.IsCompleted)
			{
				_engine.Step(fixedStep, simHoursPerSec: hoursPerSec);
				_simAccum -= fixedStep;
			}
		}

		// 消费灾难随机黑天鹅与 KOL 结盟/陷害快讯 + 底部广场实时死讯与争斗事件
		UpdateNewsBanner(dt);
		DrainWorldFeedToChatPlaza();

		// 检测到终局状态（全员覆灭灾难获胜 / 时间走完人类幸存）：自动弹出终局总结画面
		if (_engine.IsCompleted && !_endgameShown)
		{
			_endgameShown = true;
			_paused = true;
			_btnPause.Text = "▶ 继续";
			_btnShowEndgame.Visible = true;
			RefreshHudText();
			OpenEndgameSummary();
		}

		// 异步 LLM 单人真流式调度每帧非阻塞推进（纯文本高速流式，不截取玩家视口画面浪费显存）
		if (!_paused && !_engine.IsCompleted)
		{
			_llmScheduler.Tick(_engine, _activeDisasterTitle, dt);
		}

		_crowdRenderer.SyncFromSimulation(_engine.Agents, _genes, _paused ? 0f : dt * _speedMultiplier, _engine.Layout, _engine.NavGrid);
		_worldRenderer.SyncDynamicWorld(_engine, _selectedNpcId, dt);
		UpdateCameraFollow(dt);
		_camera.StepShake(dt);
		_bubblePool.UpdateBubbles(_camera, _engine.Agents, _engine.Layout, dt);

		_uiRefreshAccum += dt;
		if (_uiRefreshAccum >= 0.2f)
		{
			_uiRefreshAccum = 0f;
			RefreshHudText();
		}
	}

	/// <summary>
	/// 镜头平滑跟拍锁定目标（步行与乘车高速行驶均丝滑跟踪，同时保持右键旋转与滚轮缩放自由）
	/// </summary>
	private void UpdateCameraFollow(float dt)
	{
		if (!_followSelectedNpc || _engine == null) return;
		if (_selectedNpcId < 0 || _selectedNpcId >= _engine.Agents.Count)
		{
			_followSelectedNpc = false;
			return;
		}

		var target = _engine.Agents[_selectedNpcId];
		float groundY = WorldAndTrafficRenderer.SampleNpcFootY(target, _engine.Layout, _engine.NavGrid);
		Vector3 desired = new(target.X, groundY + 0.8f, target.Z);
		float alpha = 1f - Mathf.Exp(-12f * Mathf.Max(dt, 0.001f));
		_camera.FocusTarget = _camera.FocusTarget.Lerp(desired, alpha);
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

		// 1. 实时逐字更新该 NPC 3D 头顶气泡
		_bubblePool.ShowStreamingBubble(evt.NpcId, evt.NpcName, evt.Occupation, evt.IsKol, evt.PartialMonologue, evt.PartialSpeech);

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
		_bubblePool.ShowBubble(
			evt.NpcId, evt.NpcName, evt.Role, evt.SpeechBubble, isFocused,
			evt.IsKol, evt.IsPlayerAppointedKol, evt.Ideology, evt.FollowerCount,
			evt.Occupation, evt.DoctrineTitle, evt.ReplyToName, evt.StickerId);
		AppendChatFeedRow(evt);
		if (evt.NpcId == _selectedNpcId)
			RefreshHudText();
	}

	private void HandleDynamicDisasterInstalled(string disasterTitle, string coverageSummary)
	{
		_activeDisasterTitle = disasterTitle;
		if (_lblStreamThinkingBar != null)
			_lblStreamThinkingBar.Text = $"🌍 本局原创灾变确立：【{disasterTitle}】({coverageSummary}) — 正在生成隐藏危机谜题...";
		RefreshHudText();
	}

	private int GetSelectedPureAiPopulation() => _optScale?.Selected switch
	{
		0 => 24,
		1 => 40,
		_ => 50
	};

	private int GetSelectedMaxKols() => _optMaxKols?.Selected switch
	{
		0 => 3,
		2 => 8,
		3 => 12,
		_ => 5
	};

	private void StartNewSimulation(int pureAiPopulation, int disasterIdx)
	{
		int seed = Random.Shared.Next(1000, 9999);
		int maxKols = GetSelectedMaxKols();
		var cfg = WorldScaleConfig.CreatePureAiTown(pureAiPopulation, seed, maxKols);

		bool useAiOriginalDisaster = disasterIdx == 0;
		IDisasterModule[] modules = disasterIdx switch
		{
			0 => RandomDisasterFactory.CreateRandomDisasterSet(seed, includeClassicDisasters: true, compoundProbability: 0.35f),
			1 => RandomDisasterFactory.CreateRandomDisasterSet(seed, includeClassicDisasters: true, compoundProbability: 0.35f),
			2 => new IDisasterModule[] { new FireDisasterModule() },
			3 => new IDisasterModule[] { new PlagueDisasterModule() },
			4 => new IDisasterModule[] { new ZombieDisasterModule() },
			5 => new IDisasterModule[] { new AlienInvasionModule() },
			6 => new IDisasterModule[] { new WarBombingModule() },
			7 => new IDisasterModule[] { new FireDisasterModule(), new PlagueDisasterModule() },
			_ => RandomDisasterFactory.CreateRandomDisasterSet(seed, includeClassicDisasters: true, compoundProbability: 0.35f)
		};
		_llmScheduler.AutoGenerateDynamicDisaster = useAiOriginalDisaster;
		_activeDisasterTitle = useAiOriginalDisaster
			? "🤖AI构筑未知灾变中..."
			: string.Join(" + ", modules.Select(m => m.Name));

		_engine = new SimulationEngine(cfg, _lineageStore, modules)
		{
			ArchiveLibrary = _archiveLibrary,
			RelicBank = _relicBank
		};
		_engine.LoadWorldRelicsFromBank();
		_inspectedRelic = null;
		WorldAndTrafficRenderer.ResetNpcFootSmoothing();
		_genes = AppearanceGeneHelper.GenerateAll(seed, _engine.Agents);
		_selectedNpcId = 0;
		_followSelectedNpc = false;
		_endgameShown = false;
		_paused = false;
		_simAccum = 0f;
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

		_worldRenderer.RebuildStaticWorld(_engine);
		_camera.ResetView(cfg.MapSizeMeters);

		// 零玩家干预模式：开局完全交由全员多元轮询调度自然觉醒，绝不人为指定或强推任何 NPC
		RefreshHudText();
	}

	private void ApplySelectedLlmTrack(int idx)
	{
		switch (idx)
		{
			case 0:
				// 本地大模型（支持 Qwen4-35B-A3B / llama-server / Ollama，自动读 LLM_LOCAL_BASE_URL 与 LLM_LOCAL_MODEL）
				_llmScheduler.Mode = LLMRunMode.LocalOllama;
				_llmScheduler.Client.UpdateEndpoint(LLMTrack.LocalHighFreq, LLMTrackEndpoint.CreateLocalOllama());
				break;
			case 1:
				_llmScheduler.Mode = LLMRunMode.CloudApi;
				_llmScheduler.Client.UpdateEndpoint(LLMTrack.CloudHighQuality, LLMTrackEndpoint.CreateCloudFromEnvironment(modelOverride: "gemini-3.5-flash-lite", timeoutMs: 12000));
				break;
			case 2:
				_llmScheduler.Mode = LLMRunMode.CloudApi;
				_llmScheduler.Client.UpdateEndpoint(LLMTrack.CloudHighQuality, LLMTrackEndpoint.CreateCloudFromEnvironment(modelOverride: "gemini-3.1-flash-lite", timeoutMs: 12000));
				break;
			case 3:
				_llmScheduler.Mode = LLMRunMode.CloudApi;
				_llmScheduler.Client.UpdateEndpoint(LLMTrack.CloudHighQuality, LLMTrackEndpoint.CreateCloudFromEnvironment(modelOverride: "gemini-4-hydrogen", timeoutMs: 15000));
				break;
			default:
				_llmScheduler.Mode = LLMRunMode.DemoMock;
				break;
		}
	}

	private void ApplySelectedLlmRateLimit(int idx)
	{
		double intervalSec = idx switch
		{
			1 => 2.5,
			2 => 5.0,
			3 => 8.0,
			4 => 12.0,
			_ => 0.0
		};
		_llmScheduler?.Gate.SetMinRequestInterval(intervalSec);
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
			FocusNpcById(bestId, zoomDistance: Mathf.Min(_camera.Distance, 68f));
		}
	}

	private void BuildOverlayHud()
	{
		var canvas = new CanvasLayer { Name = "SandboxHUD" };
		AddChild(canvas);

		// 底层先挂载 15 槽位屏幕空间喊话气泡对象池（保证永远位于 HUD 面板下方且不拦截点击）
		_bubblePool = new SpeechBubblePool { Name = "SpeechBubblePool" };
		canvas.AddChild(_bubblePool);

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

		// ==================== 2. 中间自适应三栏工作区（数学上 100% 永不重叠！） ====================
		var workspaceRow = new HBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		workspaceRow.AddThemeConstantOverride("separation", 10);
		outerVBox.AddChild(workspaceRow);

		// ---------- 2A. 左侧设定抽屉（贴内容自适应高度，绝不拉通底部留空黑；超屏自动滚轮） ----------
		_leftDrawerPanel = CreateGlassPanel(hudTheme, alpha: 0.86f, padX: 8, padY: 8, radius: 10);
		_leftDrawerPanel.CustomMinimumSize = new Vector2(236f, 0f);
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
		_optDisaster.Selected = 0;
		cardExperiment.AddChild(_optDisaster);

		_optScale = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optScale.AddThemeFontSizeOverride("font_size", 12);
		_optScale.AddItem("24位独立AI (极速轮询)");
		_optScale.AddItem("40位独立AI (均衡轮询)");
		_optScale.AddItem("50位独立AI (完整小镇)");
		_optScale.Selected = 2;
		cardExperiment.AddChild(_optScale);

		_optMaxKols = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optMaxKols.AddThemeFontSizeOverride("font_size", 12);
		_optMaxKols.AddItem("KOL 上限: 3人");
		_optMaxKols.AddItem("KOL 上限: 5人 (默认)");
		_optMaxKols.AddItem("KOL 上限: 8人");
		_optMaxKols.AddItem("KOL 上限: 12人");
		_optMaxKols.Selected = 1;
		cardExperiment.AddChild(_optMaxKols);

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

		// 分组卡片 2：AI 决策大脑与按需局部看图
		var cardBrain = CreateSubCard(_leftDrawerContent, "AI 决策大脑");
		_optLlmTrack = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optLlmTrack.AddThemeFontSizeOverride("font_size", 12);
		string localModelLabel = System.Environment.GetEnvironmentVariable("LLM_LOCAL_MODEL") ?? "本地大模型";
		_optLlmTrack.AddItem($"本地 ({localModelLabel})");
		_optLlmTrack.AddItem("云端 Gemini 3.5 Flash-Lite");
		_optLlmTrack.AddItem("云端 Gemini 3.1 Flash-Lite");
		_optLlmTrack.AddItem("云端 Gemini 4 Hydrogen");
		_optLlmTrack.AddItem("离线演示台词 (Mock)");

		bool hasLocalEnv = !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("LLM_LOCAL_BASE_URL"));
		bool hasCloudKey = !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("LLM_CLOUD_API_KEY"))
						   || !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("GEMINI_API_KEY"));
		_optLlmTrack.Selected = hasLocalEnv ? 0 : (hasCloudKey ? 1 : 0);
		_optLlmTrack.ItemSelected += idx =>
		{
			ApplySelectedLlmTrack((int)idx);
			if (!_userSetRateLimitManually && _optLlmRateLimit != null)
			{
				// 云端在线 API 响应极快，默认自动切至舒适观察限速（2.5s/次）；本地慢模型默认不限速
				int autoRateIdx = ((int)idx is 1 or 2 or 3) ? 1 : 0;
				_optLlmRateLimit.Selected = autoRateIdx;
				ApplySelectedLlmRateLimit(autoRateIdx);
			}
			RefreshHudText();
		};
		cardBrain.AddChild(_optLlmTrack);

		// AI 思考节拍限速下拉框（实时生效，专治在线云端 API 响应太快刷屏/烧额度）
		_optLlmRateLimit = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optLlmRateLimit.AddThemeFontSizeOverride("font_size", 12);
		_optLlmRateLimit.AddItem("⚡ 思考节拍: 不限速 (本地推荐)");
		_optLlmRateLimit.AddItem("🎯 思考节拍: 每 2.5s 一次 (在线推荐)");
		_optLlmRateLimit.AddItem("☕ 思考节拍: 每 5.0s 一次 (细品省流)");
		_optLlmRateLimit.AddItem("🐢 思考节拍: 每 8.0s 一次 (慢镜精读)");
		_optLlmRateLimit.AddItem("🧊 思考节拍: 每 12.0s 一次 (极省模式)");
		int defaultRateIdx = _llmScheduler.Gate.MinRequestIntervalSeconds switch
		{
			>= 10.0 => 4,
			>= 6.5  => 3,
			>= 4.0  => 2,
			>= 1.0  => 1,
			_       => (_optLlmTrack.Selected is 1 or 2 or 3 ? 1 : 0)
		};
		_optLlmRateLimit.Selected = defaultRateIdx;
		ApplySelectedLlmRateLimit(defaultRateIdx);
		_optLlmRateLimit.ItemSelected += idx =>
		{
			_userSetRateLimitManually = true;
			ApplySelectedLlmRateLimit((int)idx);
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

		// 分组卡片 3：纯视觉观察图层
		var cardVisual = CreateSubCard(_leftDrawerContent, "观察图层（纯视觉）");
		var viewLayerRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		viewLayerRow.AddThemeConstantOverride("separation", 6);
		var btnRings = CreateCompactButton("👁️ 状态光环", 12);
		btnRings.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		btnRings.Pressed += () => _crowdRenderer.ShowTacticalRings = !_crowdRenderer.ShowTacticalRings;
		viewLayerRow.AddChild(btnRings);

		var btnHeatmap = CreateCompactButton("🛣️ 路况热力", 12);
		btnHeatmap.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		btnHeatmap.Pressed += () => _worldRenderer.ShowFullRoadHeatmap = !_worldRenderer.ShowFullRoadHeatmap;
		viewLayerRow.AddChild(btnHeatmap);
		cardVisual.AddChild(viewLayerRow);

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

		// ---------- 2C. 右侧 KOL 共决榜 + 分层卡片化 NPC 透视抽屉（284px 优雅窄栏） ----------
		_rightDrawerPanel = CreateGlassPanel(hudTheme, alpha: 0.88f, padX: 8, padY: 8, radius: 10);
		_rightDrawerPanel.CustomMinimumSize = new Vector2(284f, 0f);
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
		var btnFocusLeader = CreateCompactButton("👑 聚焦KOL", 12, new Color(1.0f, 0.88f, 0.52f));
		btnFocusLeader.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		btnFocusLeader.Pressed += () =>
		{
			var topKols = KolSystem.GetTopKols(_engine.Agents, maxCount: 1);
			var target = topKols.Count > 0
				? topKols[0]
				: _engine.Agents.FirstOrDefault(a => a.IsAlive && a.Role == AgentRole.CommunityLeader);
			if (target != null)
				FocusNpcById(target.Id, zoomDistance: 58f);
		};
		focusRow.AddChild(btnFocusLeader);

		var btnRandNpc = CreateCompactButton("🎲 随机NPC", 12);
		btnRandNpc.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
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

		// 右侧卡片 1：KOL 共决榜（0 KOL 时自动折叠成 1 行优雅空态提示，绝不留黑洞！）
		var kolCard = CreateSubCard(rightBox, title: null);
		_lblKolHeader = new Label
		{
			Text = "KOL 共决榜",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblKolHeader.AddThemeFontSizeOverride("font_size", 12);
		_lblKolHeader.AddThemeColorOverride("font_color", new Color(0.98f, 0.86f, 0.48f));
		kolCard.AddChild(_lblKolHeader);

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

		// 右侧卡片 2：NPC 身份、3 维直观彩色状态条 + 分色语义详情（占满剩余高度，自身丝滑滚轮无嵌套冲突！）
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

		// 顶层构建终局总结大屏、抗灾资料馆、跨轮演化大屏与保密危机线索观察窗（初始隐藏）
		BuildEndgameOverlay(canvas, hudTheme);
		BuildArchiveLibraryOverlay(canvas, hudTheme);
		BuildEvolutionOverlay(canvas, hudTheme);
		BuildCrisisOverlay(canvas, hudTheme);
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

	private void DrainWorldFeedToChatPlaza()
	{
		if (_engine == null || _chatFeedList == null) return;
		while (_engine.PendingUiFeedEvents.Count > 0)
		{
			var evt = _engine.PendingUiFeedEvents.Dequeue();
			AppendWorldEventRow(evt);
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
				_camera.Distance = Mathf.Min(_camera.Distance, 70f);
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
				_camera.Distance = Mathf.Min(_camera.Distance, 95f);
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
			var emptyLbl = new Label
			{
				Text = "📖 资料馆目前为空（尚未积累历史卷宗）。\n\n当本局演化结束时，系统会自动把高存活轮次的完整时间轴流程、单干/抱团存活对比、管用自制工具与避坑教训沉淀为典范案例存入本馆。\n后续新局中，50 位独立 AI 将能够自主选择前往市中心【城市抗灾资料馆】查阅前人经验，一代代学会如何抵御各类灾难！",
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
			_lblCrisisSubtitle.Text = "正在由本地大模型结合本局灾难与 50 位 NPC 职业动态随机生成隐藏危机蓝图...";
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
	private void FocusNpcById(int npcId, float zoomDistance = 52f)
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
		_lblLlmStats.Text = $"{_llmScheduler.StatusSummary}\n在途: {_llmScheduler.Gate.InFlightCount} · 队列: {_llmScheduler.Gate.PendingCount}";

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
			float desiredKolH = MathF.Min(126f, topKols.Count * 28f + 4f);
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
				string vType = v.Type switch { VehicleType.EvacuationBus => "疏散大巴", VehicleType.EmergencyRescue => "救援车", VehicleType.OffRoad => "越野车", _ => "私家车" };
				bb.AppendLine($"[color=#93C5FD]🚗 乘车：[/color]{vType} · 油{v.FuelRatio * 100:F0}% · {v.CurrentSpeedMps:F1}m/s");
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
