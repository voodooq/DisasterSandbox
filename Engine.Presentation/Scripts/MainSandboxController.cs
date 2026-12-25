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
	private SurvivorLineageStore _lineageStore = null!;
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
	private Label _lblStreamThinkingBar = null!;
	private VBoxContainer _chatFeedList = null!;
	private Button _btnToggleChatFeed = null!;
	private Button _btnToggleVision = null!;

	// 左侧按需局部视觉聚焦迷你预览（展示当前 AI 正在读哪张 224×224 物证图或局部特写，平时纯文本则收起）
	private TextureRect _visionPreviewRect = null!;
	private Label _lblVisionPreviewCaption = null!;
	private (TargetedVisionPayload Payload, Image PreviewImage)? _cachedEvidenceArtifact;
	// 顶部突发黑天鹅与外交权谋快讯队列
	private readonly Queue<NewsAlertEvent> _newsQueue = new();
	private NewsAlertEvent? _activeNews;
	private float _newsTimerSec;

	// 内嵌 HUD 控件引用
	private Label _lblTopStats = null!;
	private Label _lblLlmStats = null!;
	private Label _lblKolHeader = null!;
	private const int MaxKolRankSlots = 32;
	private readonly Button[] _kolRankButtons = new Button[MaxKolRankSlots];
	private readonly int[] _kolRankNpcIds = new int[MaxKolRankSlots];
	private Label _lblNpcDetail = null!;
	private OptionButton _optDisaster = null!;
	private OptionButton _optScale = null!;
	private OptionButton _optMaxKols = null!;
	private OptionButton _optLlmTrack = null!;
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

		// 跨局持久化「城市抗灾资料馆」与「幸存者代际传承仓库」：独立发布版存放在 exe 同级目录，编辑器态存放在项目根目录旁
		string dataDir = OS.HasFeature("standalone")
			? OS.GetExecutablePath().GetBaseDir()
			: ProjectSettings.GlobalizePath("res://..");
		_archiveLibrary = DisasterArchiveLibrary.LoadOrCreate(System.IO.Path.Combine(dataDir, "DisasterArchiveLibrary.json"));
		_lineageStore = SurvivorLineageStore.LoadOrCreate(System.IO.Path.Combine(dataDir, "SurvivorLineage.json"));

		_llmScheduler = new LLMScheduler(gateOptions: new TriggerGateOptions
		{
			MinBatchSize = 1,
			MaxBatchSize = 1, // 严格 1 人 1 次真 SSE 流式调用：彻底告别批量调用与批量涌现，单人 3~5s 丝滑逐字输出！
			MaxBatchWaitSeconds = 0.2,
			MaxInFlightRequests = 1,
			MaxRequestsPerSecond = 3,
			CooldownP0Seconds = 3.0,
			CooldownP1Seconds = 10.0,
			CooldownP2Seconds = 14.0
		})
		{
			UseStreamingSingleMode = true,
			AutoGenerateCrisisPlan = true,
			RequirePeerConsensusForKol = true
		};
		_llmScheduler.OnSpeechGenerated += HandleNpcSpeech;
		_llmScheduler.OnStreamThinkingUpdated += HandleStreamThinkingUpdate;
		_llmScheduler.TargetedVisionProvider = ProvideTargetedVisionForNpc;
		_llmScheduler.OnTargetedVisionUsed += HandleTargetedVisionUsed;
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
			_simAccum += dt * _speedMultiplier;
			const float fixedStep = 1f / 20f;
			int maxSubSteps = 24;
			while (_simAccum >= fixedStep && maxSubSteps-- > 0 && !_engine.IsCompleted)
			{
				_engine.Step(fixedStep, simHoursPerSec: SimulationEngine.DefaultSimHoursPerSec);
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
			_btnPause.Text = "继续";
			_btnShowEndgame.Visible = true;
			RefreshHudText();
			OpenEndgameSummary();
		}

		// 异步 LLM 单人真流式调度每帧非阻塞推进；视觉看图改为完全由 TargetedVisionProvider 按需局部触发（平时 0 截图零开销！）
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

	/// <summary>
	/// 按需局部多模态供图器（224×224 极简特征图）：
	/// - 物证分析：返回本局随机生成的 224×224 神秘视觉物证图（波形/显微切片/管网热力）；
	/// - 局部现场/物品特写：按该 NPC 的 3D 屏幕投影仅裁取周边 224×224 无 HUD 局部特写，彻底省去无用全屏像素！
	/// </summary>
	private TargetedVisionPayload? ProvideTargetedVisionForNpc(NPCAgent npc, TargetedVisionKind kind, string disasterName)
	{
		if (kind == TargetedVisionKind.CrisisEvidenceArtifact)
		{
			_cachedEvidenceArtifact ??= VisualEvidenceGenerator.CreateCrisisEvidenceArtifact(disasterName, _engine.Config.Seed);
			UpdateVisionPreview(_cachedEvidenceArtifact.Value.PreviewImage, $"🔍 {npc.Occupation}{npc.Name} 正在读 224×224 物证图");
			return _cachedEvidenceArtifact.Value.Payload;
		}

		if (kind == TargetedVisionKind.LocalHazardOrItemRoi)
		{
			try
			{
				var fullImg = GetViewport()?.GetTexture()?.GetImage();
				if (fullImg == null) return null;

				float y = WorldAndTrafficRenderer.SampleNpcFootY(npc, _engine.Layout, _engine.NavGrid);
				Vector3 worldPt = new(npc.X, y + 1.2f, npc.Z);
				bool inFront = !_camera.IsPositionBehind(worldPt);
				Vector2 screenPt = inFront ? _camera.UnprojectPosition(worldPt) : Vector2.Zero;

				string reason = npc.EquippedTool != null
					? $"装备【{npc.EquippedTool.Name}】及周边现场"
					: "周边突发火情/危险局部画面";

				var cropped = VisualEvidenceGenerator.CropLocalRoi(fullImg, screenPt, inFront, $"{npc.Occupation}{npc.Name}", reason);
				if (cropped != null)
				{
					UpdateVisionPreview(cropped.Value.PreviewImage, $"🎯 {npc.Occupation}{npc.Name} 局部特写(224×224)");
					return cropped.Value.Payload;
				}
			}
			catch (InvalidOperationException)
			{
				// 视口尚未就绪时静默跳过
			}
		}

		return null;
	}

	private void HandleDynamicDisasterInstalled(string disasterTitle, string coverageSummary)
	{
		_activeDisasterTitle = disasterTitle;
		_cachedEvidenceArtifact = null; // 按新原创灾难重新绘制 224×224 物证特征图
		if (_lblStreamThinkingBar != null)
			_lblStreamThinkingBar.Text = $"🌍 本局原创灾变确立：【{disasterTitle}】({coverageSummary}) — 正在生成隐藏危机谜题...";
		RefreshHudText();
	}

	private void HandleTargetedVisionUsed(int npcId, TargetedVisionPayload? used)
	{
		if (used == null && _lblVisionPreviewCaption != null && _visionPreviewRect != null)
		{
			_visionPreviewRect.Visible = false;
			_lblVisionPreviewCaption.Text = "⚡ 当前纯文本流式（按需看图待命中 · 省流提速）";
		}
	}

	private void UpdateVisionPreview(Image img, string caption)
	{
		if (_visionPreviewRect == null || _lblVisionPreviewCaption == null) return;
		_visionPreviewRect.Texture = ImageTexture.CreateFromImage(img);
		_visionPreviewRect.Visible = true;
		_lblVisionPreviewCaption.Text = caption;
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
			ArchiveLibrary = _archiveLibrary
		};
		_genes = AppearanceGeneHelper.GenerateAll(seed, _engine.Agents);
		_selectedNpcId = 0;
		_followSelectedNpc = false;
		_endgameShown = false;
		_paused = false;
		_simAccum = 0f;
		_btnPause.Text = "暂停";
		_btnShowEndgame.Visible = false;
		_endgameBackdrop.Visible = false;
		if (_evolutionBackdrop != null) _evolutionBackdrop.Visible = false;
		if (_libraryBackdrop != null) _libraryBackdrop.Visible = false;
		if (_crisisBackdrop != null) _crisisBackdrop.Visible = false;
		_streamingNpcId = -1;
		_streamingMonologue = string.Empty;
		_streamingSpeech = string.Empty;
		_cachedEvidenceArtifact = null;
		if (_visionPreviewRect != null) _visionPreviewRect.Visible = false;
		if (_lblVisionPreviewCaption != null) _lblVisionPreviewCaption.Text = "⚡ 当前纯文本流式（按需看图待命中）";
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

	private void HandleGroundClick(Vector3 worldPos)
	{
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

		if (bestId >= 0)
		{
			FocusNpcById(bestId, zoomDistance: Mathf.Min(_camera.Distance, 68f));
		}
	}

	private void BuildOverlayHud()
	{
		var canvas = new CanvasLayer { Name = "SandboxHUD" };
		AddChild(canvas);

		// 底层先挂载 15 槽位屏幕空间喊话气泡对象池（保证在面板下方且不拦截点击）
		_bubblePool = new SpeechBubblePool { Name = "SpeechBubblePool" };
		canvas.AddChild(_bubblePool);

		// 统一高分屏清晰字体主题（配合 project.godot canvas_items 矢量高清缩放，全屏清晰锐利）
		var hudTheme = new Theme { DefaultFontSize = 14 };

		// 顶部状态栏（使用 PanelContainer 自动包紧，绝不溢框）
		var topPanel = CreateAutoPanel(new Vector2(12, 10), hudTheme);
		canvas.AddChild(topPanel);
		var topRow = new HBoxContainer();
		topRow.AddThemeConstantOverride("separation", 10);
		topPanel.AddChild(topRow);

		_lblTopStats = new Label { Text = "初始化中..." };
		_lblTopStats.AddThemeFontSizeOverride("font_size", 14);
		topRow.AddChild(_lblTopStats);

		_btnPause = new Button { Text = "暂停" };
		_btnPause.Pressed += () =>
		{
			_paused = !_paused;
			_btnPause.Text = _paused ? "继续" : "暂停";
		};
		topRow.AddChild(_btnPause);

		_btnSpeed = new Button { Text = "1x" };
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

		var btnRestart = new Button { Text = "新局" };
		btnRestart.Pressed += () => StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
		topRow.AddChild(btnRestart);

		_btnUiScale = new Button { Text = "字号:标准" };
		_btnUiScale.Pressed += () =>
		{
			_uiScaleFactor = _uiScaleFactor < 1.1f ? 1.25f : (_uiScaleFactor < 1.4f ? 1.5f : 1.0f);
			GetWindow().ContentScaleFactor = _uiScaleFactor;
			_btnUiScale.Text = _uiScaleFactor < 1.1f ? "字号:标准" : (_uiScaleFactor < 1.4f ? "字号:大" : "字号:特大");
		};
		topRow.AddChild(_btnUiScale);

		_btnOpenLibrary = new Button { Text = $"📚 资料馆({_archiveLibrary.Count})" };
		_btnOpenLibrary.AddThemeColorOverride("font_color", new Color(0.58f, 0.90f, 1.0f));
		_btnOpenLibrary.Pressed += OpenArchiveLibraryViewer;
		topRow.AddChild(_btnOpenLibrary);

		_btnOpenEvolution = new Button { Text = $"🧬 演化({_lineageStore.CompletedGenerations}轮)" };
		_btnOpenEvolution.AddThemeColorOverride("font_color", new Color(0.62f, 0.96f, 0.72f));
		_btnOpenEvolution.Pressed += OpenEvolutionViewer;
		topRow.AddChild(_btnOpenEvolution);

		_btnOpenCrisis = new Button { Text = "🧩 线索(0/3)" };
		_btnOpenCrisis.AddThemeColorOverride("font_color", new Color(1.0f, 0.84f, 0.44f));
		_btnOpenCrisis.Pressed += OpenCrisisViewer;
		topRow.AddChild(_btnOpenCrisis);

		_btnShowEndgame = new Button { Text = "📊 终局总结", Visible = false };
		_btnShowEndgame.AddThemeColorOverride("font_color", new Color(1.0f, 0.88f, 0.40f));
		_btnShowEndgame.Pressed += OpenEndgameSummary;
		topRow.AddChild(_btnShowEndgame);

		// 顶部中央突发黑天鹅/外交权谋快讯横幅（不遮挡地图，带一键飞镜头定位按钮）
		BuildNewsBanner(canvas, hudTheme);

		// 左侧实验设定面板（紧凑 226px 宽度 + 内置上下滚动 + 一键收起/展开，大幅释放左侧 3D 视野）
		var leftPanel = CreateAutoPanel(Vector2.Zero, hudTheme);
		leftPanel.ClipContents = true;
		leftPanel.AnchorLeft = 0f;
		leftPanel.AnchorRight = 0f;
		leftPanel.AnchorTop = 0f;
		leftPanel.AnchorBottom = 1f;
		leftPanel.OffsetLeft = 10f;
		leftPanel.OffsetRight = 236f;
		leftPanel.OffsetTop = 54f;
		leftPanel.OffsetBottom = -12f;
		canvas.AddChild(leftPanel);

		var leftRoot = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		leftRoot.AddThemeConstantOverride("separation", 4);
		leftPanel.AddChild(leftRoot);

		var leftHeader = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		var lblLeftTitle = new Label
		{
			Text = "🔭 实验设定",
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lblLeftTitle.AddThemeFontSizeOverride("font_size", 13);
		leftHeader.AddChild(lblLeftTitle);

		var leftScroll = new ScrollContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};

		bool leftExpanded = true;
		var btnToggleLeft = new Button { Text = "收起" };
		btnToggleLeft.AddThemeFontSizeOverride("font_size", 11);
		btnToggleLeft.Pressed += () =>
		{
			leftExpanded = !leftExpanded;
			leftScroll.Visible = leftExpanded;
			leftPanel.AnchorBottom = leftExpanded ? 1f : 0f;
			leftPanel.OffsetBottom = leftExpanded ? -12f : 94f;
			btnToggleLeft.Text = leftExpanded ? "收起" : "展开";
		};
		leftHeader.AddChild(btnToggleLeft);
		leftRoot.AddChild(leftHeader);
		leftRoot.AddChild(leftScroll);

		var leftBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		leftBox.AddThemeConstantOverride("separation", 5);
		leftScroll.AddChild(leftBox);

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
		leftBox.AddChild(_optDisaster);

		_optScale = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optScale.AddThemeFontSizeOverride("font_size", 12);
		_optScale.AddItem("24位独立AI (极速轮询)");
		_optScale.AddItem("40位独立AI (均衡轮询)");
		_optScale.AddItem("50位独立AI (完整小镇)");
		_optScale.Selected = 2;
		leftBox.AddChild(_optScale);

		_optMaxKols = new OptionButton { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_optMaxKols.AddThemeFontSizeOverride("font_size", 12);
		_optMaxKols.AddItem("KOL 上限: 3人");
		_optMaxKols.AddItem("KOL 上限: 5人 (默认)");
		_optMaxKols.AddItem("KOL 上限: 8人");
		_optMaxKols.AddItem("KOL 上限: 12人");
		_optMaxKols.Selected = 1;
		leftBox.AddChild(_optMaxKols);

		var btnApply = new Button { Text = "应用配置并开新局", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		btnApply.AddThemeFontSizeOverride("font_size", 12);
		btnApply.Pressed += () => StartNewSimulation(GetSelectedPureAiPopulation(), _optDisaster.Selected);
		leftBox.AddChild(btnApply);

		var lblObserverRule = new Label
		{
			Text = "🔒 零干预：单干、抱团、建派、抢粮、结盟或互斗均由AI自主推理。",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lblObserverRule.AddThemeFontSizeOverride("font_size", 11);
		lblObserverRule.AddThemeColorOverride("font_color", new Color(0.76f, 0.90f, 0.78f));
		leftBox.AddChild(lblObserverRule);

		var lblLayerTitle = new Label { Text = "观察图层（纯视觉）" };
		lblLayerTitle.AddThemeFontSizeOverride("font_size", 12);
		leftBox.AddChild(lblLayerTitle);

		var viewLayerRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		viewLayerRow.AddThemeConstantOverride("separation", 4);
		var btnRings = new Button { Text = "👁️ 光环", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		btnRings.AddThemeFontSizeOverride("font_size", 12);
		btnRings.Pressed += () => _crowdRenderer.ShowTacticalRings = !_crowdRenderer.ShowTacticalRings;
		viewLayerRow.AddChild(btnRings);

		var btnHeatmap = new Button { Text = "🛣️ 热力", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		btnHeatmap.AddThemeFontSizeOverride("font_size", 12);
		btnHeatmap.Pressed += () => _worldRenderer.ShowFullRoadHeatmap = !_worldRenderer.ShowFullRoadHeatmap;
		viewLayerRow.AddChild(btnHeatmap);
		leftBox.AddChild(viewLayerRow);

		// 单轨本地高智商大模型 / 云端 API / 离线 Mock 切换
		var lblBrainTitle = new Label { Text = "AI 决策大脑" };
		lblBrainTitle.AddThemeFontSizeOverride("font_size", 12);
		leftBox.AddChild(lblBrainTitle);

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
			RefreshHudText();
		};
		leftBox.AddChild(_optLlmTrack);

		_btnToggleVision = new Button { Text = "👁️ 按需局部看图:开", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_btnToggleVision.AddThemeFontSizeOverride("font_size", 12);
		_btnToggleVision.Pressed += () =>
		{
			_llmScheduler.EnableVision = !_llmScheduler.EnableVision;
			_btnToggleVision.Text = _llmScheduler.EnableVision ? "👁️ 按需局部看图:开" : "👁️ 按需局部看图:关";
			if (!_llmScheduler.EnableVision)
			{
				_llmScheduler.LatestSceneImageBase64 = null;
				if (_visionPreviewRect != null) _visionPreviewRect.Visible = false;
				if (_lblVisionPreviewCaption != null) _lblVisionPreviewCaption.Text = "⚡ 已切全纯文本流式";
			}
		};
		leftBox.AddChild(_btnToggleVision);

		_lblLlmStats = new Label
		{
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblLlmStats.AddThemeFontSizeOverride("font_size", 11);
		_lblLlmStats.AddThemeColorOverride("font_color", new Color(0.68f, 0.88f, 1.0f));
		leftBox.AddChild(_lblLlmStats);

		// 局部多模态聚焦预览：平时纯文本时不占屏，触发物证图或 224×224 局部特写时亮出 AI 此刻真正在看的小图！
		_lblVisionPreviewCaption = new Label
		{
			Text = "⚡ 纯文本流式（按需看图待命）",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblVisionPreviewCaption.AddThemeFontSizeOverride("font_size", 11);
		_lblVisionPreviewCaption.AddThemeColorOverride("font_color", new Color(0.76f, 0.90f, 0.86f));
		leftBox.AddChild(_lblVisionPreviewCaption);

		_visionPreviewRect = new TextureRect
		{
			Visible = false,
			CustomMinimumSize = new Vector2(112, 112),
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
			StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
			SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter
		};
		leftBox.AddChild(_visionPreviewRect);

		// 右侧 KOL 势力榜 + 可滚动 NPC 透视面板（紧凑 268px 宽度 + 下移 54px 彻底避开顶部线索按钮 + 上下滚动 + 一键收起）
		var rightPanel = CreateAutoPanel(Vector2.Zero, hudTheme);
		rightPanel.ClipContents = true;
		rightPanel.AnchorLeft = 1f;
		rightPanel.AnchorRight = 1f;
		rightPanel.AnchorTop = 0f;
		rightPanel.AnchorBottom = 1f;
		rightPanel.OffsetLeft = -278f;
		rightPanel.OffsetRight = -10f;
		rightPanel.OffsetTop = 54f;
		rightPanel.OffsetBottom = -12f;
		canvas.AddChild(rightPanel);

		var rightBox = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		rightBox.AddThemeConstantOverride("separation", 5);
		rightPanel.AddChild(rightBox);

		var focusRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		focusRow.AddThemeConstantOverride("separation", 4);
		var btnFocusLeader = new Button { Text = "👑 聚焦KOL", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		btnFocusLeader.AddThemeFontSizeOverride("font_size", 12);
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

		var btnRandNpc = new Button { Text = "🎲 随机NPC", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		btnRandNpc.AddThemeFontSizeOverride("font_size", 12);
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

		var rightContentBox = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		rightContentBox.AddThemeConstantOverride("separation", 5);

		bool rightExpanded = true;
		var btnToggleRight = new Button { Text = "收起" };
		btnToggleRight.AddThemeFontSizeOverride("font_size", 11);
		btnToggleRight.Pressed += () =>
		{
			rightExpanded = !rightExpanded;
			rightContentBox.Visible = rightExpanded;
			rightPanel.AnchorBottom = rightExpanded ? 1f : 0f;
			rightPanel.OffsetBottom = rightExpanded ? -12f : 96f;
			btnToggleRight.Text = rightExpanded ? "收起" : "展开";
		};
		focusRow.AddChild(btnToggleRight);
		rightBox.AddChild(focusRow);
		rightBox.AddChild(rightContentBox);

		_lblKolHeader = new Label
		{
			Text = "=== KOL 势力榜 ===",
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblKolHeader.AddThemeFontSizeOverride("font_size", 12);
		_lblKolHeader.AddThemeColorOverride("font_color", new Color(0.98f, 0.88f, 0.54f));
		rightContentBox.AddChild(_lblKolHeader);

		// 可滚动 KOL 排行榜容器（自适应窄宽度，支持任意多 KOL 滚轮翻阅）
		var kolScroll = new ScrollContainer
		{
			CustomMinimumSize = new Vector2(0, 114),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		rightContentBox.AddChild(kolScroll);

		var kolListBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		kolListBox.AddThemeConstantOverride("separation", 3);
		kolScroll.AddChild(kolListBox);

		for (int i = 0; i < _kolRankButtons.Length; i++)
		{
			int slotIndex = i;
			_kolRankNpcIds[slotIndex] = -1;
			var btn = new Button
			{
				Visible = false,
				Alignment = HorizontalAlignment.Left,
				ClipText = true,
				SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
				CustomMinimumSize = new Vector2(0, 24)
			};
			btn.AddThemeFontSizeOverride("font_size", 12);
			btn.Pressed += () => FocusNpcById(_kolRankNpcIds[slotIndex]);
			_kolRankButtons[slotIndex] = btn;
			kolListBox.AddChild(btn);
		}

		rightContentBox.AddChild(new HSeparator());

		// 可滚动 NPC 详细档案与记忆阅读区（占满右侧剩余高度，自动换行 + 上下滚动看全所有信息！）
		var detailScroll = new ScrollContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		rightContentBox.AddChild(detailScroll);

		_lblNpcDetail = new Label
		{
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblNpcDetail.AddThemeFontSizeOverride("font_size", 12);
		detailScroll.AddChild(_lblNpcDetail);

		// 底部中区挂载「全城实时互动聊天窗（含彩色图片表情贴纸 + @回复 + 点击定位）」
		BuildLiveChatFeed(canvas, hudTheme);

		// 顶层构建终局总结大屏、抗灾资料馆、跨轮演化大屏与保密危机线索观察窗（初始隐藏）
		BuildEndgameOverlay(canvas, hudTheme);
		BuildArchiveLibraryOverlay(canvas, hudTheme);
		BuildEvolutionOverlay(canvas, hudTheme);
		BuildCrisisOverlay(canvas, hudTheme);
	}

	private void BuildLiveChatFeed(CanvasLayer canvas, Theme hudTheme)
	{
		_chatFeedPanel = CreateAutoPanel(Vector2.Zero, hudTheme);
		_chatFeedPanel.AnchorLeft = 0.21f;
		_chatFeedPanel.AnchorRight = 0.77f;
		_chatFeedPanel.AnchorTop = 1.0f;
		_chatFeedPanel.AnchorBottom = 1.0f;
		_chatFeedPanel.OffsetLeft = 0f;
		_chatFeedPanel.OffsetRight = 0f;
		_chatFeedPanel.OffsetTop = -202f;
		_chatFeedPanel.OffsetBottom = -10f;
		_chatFeedPanel.ClipContents = true;
		canvas.AddChild(_chatFeedPanel);

		var root = new VBoxContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		root.AddThemeConstantOverride("separation", 4);
		_chatFeedPanel.AddChild(root);

		var header = new HBoxContainer();
		var lblTitle = new Label
		{
			Text = "💬 全城实时动态·互动·争斗与死讯广场（点击定位 · 画面与AI同步可见）",
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		lblTitle.AddThemeFontSizeOverride("font_size", 12);
		lblTitle.AddThemeColorOverride("font_color", new Color(0.64f, 0.92f, 1.0f));
		header.AddChild(lblTitle);

		_btnToggleChatFeed = new Button { Text = "收起" };
		_btnToggleChatFeed.AddThemeFontSizeOverride("font_size", 11);
		_btnToggleChatFeed.Pressed += () =>
		{
			_chatFeedExpanded = !_chatFeedExpanded;
			_chatFeedList.GetParent<Control>().Visible = _chatFeedExpanded;
			_chatFeedPanel.OffsetTop = _chatFeedExpanded ? -202f : -66f;
			_btnToggleChatFeed.Text = _chatFeedExpanded ? "收起" : "展开";
		};
		header.AddChild(_btnToggleChatFeed);
		root.AddChild(header);

		// 实时单人 SSE 流式思考呼吸栏：逐字呈现当前正在思考的那 1 位独立 AI 灵魂
		_lblStreamThinkingBar = new Label
		{
			Text = "⚡ 单人流式就绪：等待第一位独立灵魂开始思考...",
			ClipText = true,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_lblStreamThinkingBar.AddThemeFontSizeOverride("font_size", 12);
		_lblStreamThinkingBar.AddThemeColorOverride("font_color", new Color(0.84f, 0.78f, 1.0f));
		root.AddChild(_lblStreamThinkingBar);

		var scroll = new ScrollContainer
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill,
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};
		root.AddChild(scroll);

		_chatFeedList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
		_chatFeedList.AddThemeConstantOverride("separation", 4);
		scroll.AddChild(_chatFeedList);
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

	private void BuildNewsBanner(CanvasLayer canvas, Theme hudTheme)
	{
		_newsBannerPanel = new PanelContainer
		{
			Theme = hudTheme,
			Visible = false,
			AnchorLeft = 0.5f,
			AnchorRight = 0.5f,
			OffsetLeft = -310f,
			OffsetRight = 310f,
			OffsetTop = 60f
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
		canvas.AddChild(_newsBannerPanel);

		var row = new HBoxContainer();
		row.AddThemeConstantOverride("separation", 10);
		_newsBannerPanel.AddChild(row);

		_lblNewsBanner = new Label
		{
			AutowrapMode = TextServer.AutowrapMode.WordSmart,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			CustomMinimumSize = new Vector2(490, 0)
		};
		_lblNewsBanner.AddThemeFontSizeOverride("font_size", 14);
		row.AddChild(_lblNewsBanner);

		_btnNewsLocate = new Button { Text = "📍定位" };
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
			rankSb.AppendLine("  尚未完成第 1 轮实验。每局结束后，幸存者会自动封存记忆进入下一轮，此处将实时汇总各路线的存活率高低！");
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
		_lblCrisisSubtitle.Text = revealedAll
			? $"真相已揭晓：《{plan.Title}》（{sourceTag}） | 总进度：{plan.SolvedStepCount}/{plan.TotalStepCount}"
			: $"本局隐藏危机方案已就绪（{sourceTag} · 对观察者与 NPC 全程保密） | 攻克进度：{plan.SolvedStepCount}/{plan.TotalStepCount}";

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
				? $"\n📚 抗灾资料馆已归档：{archOutcome.Reason}（当前共 {_archiveLibrary.Count} 卷，供后续 AI 自主研读进化！）"
				: $"\n📚 资料馆评估：{archOutcome.Reason}（当前馆藏 {_archiveLibrary.Count} 卷）";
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
		leftSb.AppendLine($"【宏观与死因归因】安全区存活: {report.SafeZoneSurvivors}人 | 峰值死锁路: {report.PeakRoadDeadlockPercent:F1}% | 弃车: {report.AbandonedVehicles}辆");
		leftSb.AppendLine($"【权谋与发明】结盟:{report.TotalAlliances} 陷害:{report.TotalSabotages} 断粮叛逃:{report.TotalStarvationDefections} | 自制工具:{report.TotalToolsCrafted}件(生效{report.TotalToolSaves}次)");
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

		// 右侧：KOL 势力最终胜负排行
		var rightSb = new StringBuilder();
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
				string loc = p.InSafeZone ? "📍北山安全区" : "🏙️城区/野外";
				string roleTag = p.IsKol ? $"👑KOL·{p.Occupation}" : p.Occupation;
				string toolTag = !string.IsNullOrEmpty(p.EquippedToolName) ? $" · 🛠️{p.EquippedToolName}" : "";
				var itemBtn = new Button
				{
					Alignment = HorizontalAlignment.Left,
					ClipText = true,
					SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
					CustomMinimumSize = new Vector2(0, 28),
					Text = $" #{i + 1,-3} {p.Name} [{roleTag}] · {p.FactionLabel}{toolTag} | 血{p.Health * 100:F0}% · 粮{p.SuppliesDays:F1}天 · {loc} | {p.LastMemory}"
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
					Text = $" ☠️ {p.Name} [{(p.IsKol ? $"KOL·{p.Occupation}" : p.Occupation)}] · {p.FactionLabel} | 死因:{SurvivalReport.GetDeathCauseLabel(p.CauseOfDeath)} | 临终:{p.LastMemory}"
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

	private static PanelContainer CreateAutoPanel(Vector2 pos, Theme theme)
	{
		var panel = new PanelContainer { Position = pos, Theme = theme };
		var style = new StyleBoxFlat
		{
			BgColor = new Color(0.06f, 0.09f, 0.16f, 0.88f),
			CornerRadiusTopLeft = 10, CornerRadiusTopRight = 10,
			CornerRadiusBottomLeft = 10, CornerRadiusBottomRight = 10,
			BorderColor = new Color(0.45f, 0.58f, 0.75f, 0.38f),
			BorderWidthLeft = 1, BorderWidthRight = 1, BorderWidthTop = 1, BorderWidthBottom = 1,
			ContentMarginLeft = 10, ContentMarginRight = 10, ContentMarginTop = 8, ContentMarginBottom = 8
		};
		panel.AddThemeStyleboxOverride("panel", style);
		return panel;
	}

	private void RefreshHudText()
	{
		if (_engine == null) return;
		int alive = _engine.Agents.Count(a => a.IsAlive);
		int awakened = _engine.Agents.Count(a => a.AiDecisionCount > 0);
		string tStr = _engine.RemainingCountdownHours >= 0
			? $"T-{_engine.RemainingCountdownHours:F1}h"
			: $"T+{MathF.Abs(_engine.RemainingCountdownHours):F1}h";

		string genTag = _engine.StartingVeteranCount > 0
			? $"第{_engine.GenerationNumber}轮(老兵{_engine.StartingVeteranCount}/新{_engine.StartingNewcomerCount})"
			: $"第{_engine.GenerationNumber}轮";
		string covTag = _engine.Disasters.Count > 0 && !_activeDisasterTitle.StartsWith("🤖AI构筑")
			? $"[{_engine.GetDisasterCoverageSummary()}]"
			: string.Empty;
		_lblTopStats.Text = $"🔭{genTag}·{_activeDisasterTitle}{covTag} | 觉醒 {awakened}/{_engine.Agents.Count} | {tStr} | 存活 {alive}/{_engine.Agents.Count} | 进馆 {_engine.ArchiveStudiesThisRun}人 | 弃车 {_engine.Roads.TotalAbandonedVehicles}";
		if (_btnOpenLibrary != null)
			_btnOpenLibrary.Text = $"📚 资料馆({_archiveLibrary.Count})";
		if (_btnOpenEvolution != null)
			_btnOpenEvolution.Text = $"🧬 演化({_lineageStore.CompletedGenerations}轮)";
		if (_btnOpenCrisis != null)
		{
			var cp = _engine.CrisisPlan;
			_btnOpenCrisis.Text = cp != null ? $"🧩 线索({cp.SolvedStepCount}/{cp.TotalStepCount})" : "🧩 线索(生成中)";
		}
		_lblLlmStats.Text = $"AI状态: {_llmScheduler.StatusSummary}\n在途请求:{_llmScheduler.Gate.InFlightCount} | 队列:{_llmScheduler.Gate.PendingCount}";

		var topKols = KolSystem.GetTopKols(_engine.Agents, maxCount: _kolRankButtons.Length);
		int totalKols = _engine.Agents.Count(a => a.IsAlive && a.IsKol);
		int totalFollowers = _engine.Agents.Count(a => a.IsAlive && a.FollowingKolId != null);
		int candCount = KolSystem.GetActiveCandidates(_engine.Agents, maxCount: 10).Count;
		string candTag = candCount > 0 ? $" 推举:{candCount}" : string.Empty;
		_lblKolHeader.Text = $"=== KOL共决榜 (活:{totalKols}/{_engine.Kols.MaxKols}{candTag} 徒:{totalFollowers} 盟:{_engine.Kols.TotalAlliancesFormed} 器:{_engine.Kols.TotalToolsCrafted}) ===";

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
			string mem = n.Memories.Count > 0
				? string.Join("\n", n.Memories.Take(6).Select(m => $"• [{m.SimHour:F1}h] {m.Summary}"))
				: "• 暂无重大记忆";

			string kolStatus;
			if (n.IsKol)
			{
				string allyStr = n.AlliedKolId is int aid && aid >= 0 && aid < _engine.Agents.Count
					? _engine.Agents[aid].Name
					: "无";
				kolStatus =
					$"👑 {(n.IsPlayerAppointedKol ? "玩家册封KOL" : "自然涌现KOL")} [{KolSystem.GetKolDoctrineTitle(n)}] 追随:{n.FollowerCount}人\n" +
					$"公粮:{n.FactionSupplies:F1} | 盟友:{allyStr} | 陷害:{n.SabotageCount} 被算计:{n.BetrayedCount}\n" +
					$"宣言: {n.KolManifesto}";
			}
			else if (n.FollowingKolId is int kid && kid >= 0 && kid < _engine.Agents.Count)
			{
				kolStatus = $"追随 KOL: {_engine.Agents[kid].Name} [{KolSystem.GetKolDoctrineTitle(_engine.Agents[kid])}] (忠诚:{n.Allegiance * 100:F0}%)";
			}
			else
			{
				string extraCand = string.Empty;
				if (!string.IsNullOrWhiteSpace(n.ProposedInitiativeTitle))
					extraCand = $"\n📣 发起倡议【{n.ProposedInitiativeTitle}】(待同伴响应·{n.EndorserNpcIds.Count}票)";
				else if (n.EndorserNpcIds.Count > 0)
					extraCand = $"\n🙋 已获同伴推举: {n.EndorserNpcIds.Count} 票（达2票共识成KOL）";
				kolStatus = $"阵营: 独立求生者（单打独斗，未加入任何派系）{extraCand}";
			}

			string llmBlock;
			var dir = n.ActiveDirective;
			string routeDesc = n.MovePlan != null
				? n.MovePlan.DescribeShort(_engine.Agents)
				: (!string.IsNullOrWhiteSpace(n.AiTargetIntent) ? n.AiTargetIntent : "自主巡游");
			if (_streamingNpcId == n.Id)
			{
				llmBlock =
					$"--- ⚡ 正在流式独立思考中... ---\n" +
					$"实时独白: {(_streamingMonologue.Length > 0 ? _streamingMonologue + "▍" : "正在分析线索与路线▍")}\n" +
					$"实时发言: {(_streamingSpeech.Length > 0 ? $"「{_streamingSpeech}▍」" : "构思中...")}";
			}
			else if (dir != null)
			{
				string followDecision = dir.WantFollowKolId is int fk && fk >= 0 && fk < _engine.Agents.Count
					? $"投靠 {_engine.Agents[fk].Name}"
					: (n.IsKol ? "领袖自主号召" : "保持独立观望");
				llmBlock =
					$"--- AI 最近独立决策 (累计思考 {n.AiDecisionCount} 次) ---\n" +
					$"喊话: 「{(string.IsNullOrEmpty(dir.SpeechBubble) ? "沉默观察" : dir.SpeechBubble)}」\n" +
					$"独白: {(string.IsNullOrEmpty(dir.InnerMonologue) ? "暂无" : dir.InnerMonologue)}\n" +
					$"自主路线: {routeDesc} | 态度: {followDecision}";
			}
			else
			{
				llmBlock = "--- AI 独立决策 ---\n排队等待 AI 大脑首次流式唤醒...";
			}
			string clueStatusLine = n.KnownClues.Count > 0
				? $"🔎 掌握保密线索: {n.KnownClues.Count} 条（贡献化解尝试:{n.CrisisContributionsCount}次）\n"
				: string.Empty;

			string supplyWarn = n.SuppliesDays < 0.7f ? "(饥饿!)" : "";
			string vehicleLine = string.Empty;
			if (n.VehicleId is int vid && vid >= 0 && vid < _engine.Vehicles.Count)
			{
				var v = _engine.Vehicles[vid];
				string vType = v.Type switch
				{
					VehicleType.EvacuationBus   => "疏散大巴",
					VehicleType.EmergencyRescue => "救援车",
					VehicleType.OffRoad         => "越野车",
					_                           => "私家车"
				};
				string ramNote = v.ZombiesRammed > 0 ? $" | 💥撞尸:{v.ZombiesRammed}" : "";
				vehicleLine = $"🚗 乘车中: {vType} | 汽油:{v.FuelRatio * 100:F0}% | 车速:{v.CurrentSpeedMps:F1}m/s{ramNote}\n";
			}
			string personaLine = !string.IsNullOrWhiteSpace(n.PersonaBio)
				? $"🧠 独立人格: {n.PersonaBio} (自主思考:{n.AiDecisionCount}次)\n"
				: $"🧠 独立人格: 等待 AI 大脑首次灵魂唤醒... (自主思考:{n.AiDecisionCount}次)\n";
			string toolLine = n.EquippedTool != null
				? $"🛠️ 自制装备: 【{n.EquippedTool.Name}】[{n.EquippedTool.GetPrimaryEffectTag()}] 耐久:{n.EquippedTool.Durability * 100:F0}% (生效:{n.EquippedTool.UsesCount}次)\n"
				: string.Empty;
			string studyBadge = !string.IsNullOrWhiteSpace(n.StudiedArchiveCode) ? $"[{n.StudiedArchiveCode}] " : string.Empty;
			string digestTag = !string.IsNullOrWhiteSpace(n.PendingArchiveDigestText) ? " (⏳正在消化卸卷)" : string.Empty;
			string studyLine = n.HasStudiedArchive
				? $"📚 资料馆选读: {studyBadge}《{n.StudiedArchiveTitle}》{digestTag}\n"
				: (_archiveLibrary.Count > 0 ? $"📚 资料馆索引: 可自选查阅 ({_archiveLibrary.Count}卷)\n" : string.Empty);
			string insightLine = string.Empty;
			if (n.PersonalInsights.Count > 0)
			{
				string teachTag = n.TimesTaughtOthers > 0 ? $" | 🎓已传授:{n.TimesTaughtOthers}次" : string.Empty;
				insightLine = $"💡 个人学习心得 ({n.PersonalInsights.Count}/2{teachTag}):\n" +
					string.Join("\n", n.PersonalInsights.Select(ins => $"  · {ins}")) + "\n";
			}
			string vetBadge = n.SurvivedGenerations > 0
				? $" [🏅第{n.SurvivedGenerations + 1}世老兵·已活{n.SurvivedGenerations}轮]"
				: " [🌱本轮新人]";
			string vetMemLine = n.VeteranLessons.Count > 0
				? $"🧬 前世生死记忆: {n.VeteranLessons[0]}\n"
				: string.Empty;
			string followTag = _followSelectedNpc ? " [🎯镜头跟拍中·左键拖拽解除]" : "";
			_lblNpcDetail.Text =
				$"{n.Name} · {n.Occupation}{vetBadge}{followTag}\n" +
				$"{(n.InSafeZone ? "北山安全区" : "城区/途中")} | 个人粮:{n.SuppliesDays:F1}天{supplyWarn}\n" +
				personaLine +
				vetMemLine +
				studyLine +
				insightLine +
				clueStatusLine +
				vehicleLine +
				toolLine +
				$"{kolStatus}\n" +
				$"动作: {(n.IsAlive ? n.CurrentAction.ToString() : $"遇难({SurvivalReport.GetAgentDeathCauseLabel(n)})")} | 血:{n.Health * 100:F0}% 信:{n.DisasterConfidence * 100:F0}% 恐:{n.Panic * 100:F0}%\n" +
				$"{llmBlock}\n" +
				$"--- 近期记忆 ---\n{mem}";
		}
	}
}
