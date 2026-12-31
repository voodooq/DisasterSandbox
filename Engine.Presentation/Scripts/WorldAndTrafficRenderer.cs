using System;
using System.Collections.Generic;
using Core.Simulation;
using Core.Simulation.Agents;
using Core.Simulation.Broadcast;
using Core.Simulation.Disasters;
using Core.Simulation.Traffic;
using Core.Simulation.World;
using Engine.Presentation.Camera;
using Godot;

namespace Engine.Presentation.World;

/// <summary>
/// 真实比例 3D 城市世界渲染器（与 Core.Simulation.CityLayout 单一数据源严格同步）：
/// - 程序化 3D 起伏地形（城市平地 -> 中心公园 -> 郊区乡村 -> 旷野丘陵 -> 北部起伏山脉）
/// - 真实分级柏油路 + 黄色中心线 + 凸起人行道缘石 + 可切换道路压力热力层
/// - 零占道 Kenney 写字楼 / 商业楼 / 郊区民房（斜坡自带混凝土防悬空地基）与数百棵林木
/// - 4 类精准比例 Kenney 载具（靠右行驶、随路坡俯仰、弃车斜停）与火势/浓烟/病原体特效
/// </summary>
public partial class WorldAndTrafficRenderer : Node3D
{
	[ExportGroup("自定义载具模型 (留空自动从 Assets/Models 提取 Kenney .glb)")]
	[Export] public Mesh? PrivateCarMesh { get; set; }
	[Export] public Mesh? EvacuationBusMesh { get; set; }
	[Export] public Mesh? EmergencyRescueMesh { get; set; }
	[Export] public Mesh? OffRoadMesh { get; set; }
	[Export] public float VehicleModelScale { get; set; } = 1.45f;
	[Export] public float VehicleYawOffsetDeg { get; set; } = 0.0f;

	[ExportGroup("自定义建筑与植被模型数组 (留空自动提取 Kenney .glb)")]
	[Export] public Godot.Collections.Array<Mesh> SkyscraperMeshes { get; set; } = new();
	[Export] public Godot.Collections.Array<Mesh> CommercialMeshes { get; set; } = new();
	[Export] public Godot.Collections.Array<Mesh> SuburbBuildingMeshes { get; set; } = new();
	[Export] public Mesh? TreeLargeMesh { get; set; }
	[Export] public Mesh? TreeSmallMesh { get; set; }

	/// <summary>
	/// 道路热力图开关：关闭时仅对拥堵/死锁/断桥路段显示警示带，开启时全网显示绿-黄-红-紫 BPR 热力
	/// </summary>
	public bool ShowFullRoadHeatmap { get; set; } = false;

	private Node3D _staticWorldRoot = null!;
	private readonly RoadNetworkBeautifier _roadBeautifier = new();
	private MultiMeshInstance3D _roadHeatmapMmi = null!;
	private MultiMeshInstance3D _kolBeaconMmi = null!;
	private MultiMeshInstance3D _kolAuraMmi = null!;
	private MultiMeshInstance3D _shelterDomeMmi = null!;
	private MultiMeshInstance3D _shelterRingMmi = null!;
	private MultiMeshInstance3D _shelterBeaconMmi = null!;
	private MultiMeshInstance3D _relicBeaconMmi = null!;
	private MultiMeshInstance3D _relicRingMmi = null!;

	// 城郊固定停机坪与 3D 应急直升机动态节点（预热旋翼加速 + 起飞垂直拉升飞离天际）
	private Node3D? _heliRoot;
	private Node3D? _heliMainRotor;
	private Node3D? _heliTailRotor;
	private StandardMaterial3D? _heliBodyMat;
	private readonly List<StandardMaterial3D> _helipadLightMats = new(4);
	private float _heliDepartAnimSec;
	public bool IsHeliTakeoffActive { get; private set; }
	public float ActiveHeliTakeoffElapsedSec => _heliDepartAnimSec;
	public Vector3? ActiveHeliTakeoffWorldPos =>
		IsHeliTakeoffActive && _heliRoot != null && _heliRoot.Visible
			? _heliRoot.GlobalPosition
			: null;
	private float _heliRotorAngle;
	private DisasterVfxManager _vfxManager = null!;
	private MeshInstance3D _selectionRing = null!;
	private const int MaxSaboteurRevealSlots = 4;
	private readonly MeshInstance3D[] _saboteurRevealRings = new MeshInstance3D[MaxSaboteurRevealSlots];
	private readonly MeshInstance3D[] _saboteurRevealBeacons = new MeshInstance3D[MaxSaboteurRevealSlots];

	// V1 全域风化与世界空间积雪/积沙覆盖层材质 + 动态地貌 PBR 地形材质
	private ShaderMaterial? _terrainShaderMat;
	private ShaderMaterial? _weatherOverlayMat;
	private ShaderMaterial? _strataShaderMat;
	private ShaderMaterial? _waterSurfaceMat;
	private ShaderMaterial? _waterSideMat;
	private StandardMaterial3D? _waterSurfaceLiteMat;
	private StandardMaterial3D? _waterSideLiteMat;
	private ShaderMaterial? _studioFloorShaderMat;
	private StandardMaterial3D? _studioFloorFallbackMat;
	private MeshInstance3D? _waterSurfaceNode;
	private MeshInstance3D? _waterSlicesNode;
	private MeshInstance3D? _studioFloorNode;
	private bool _cloudCpuLite;
	private float _curWaterLevel;
	private float _curIceAmount;
	private float _curDisasterSeverity;
	private BiomeThemeProfile _activeBiomeTheme = MiniatureBattlefieldConfig.GetPreset(BiomeThemeKind.Temperate);
	private readonly List<MultiMeshInstance3D> _weatherTargetPools = new(48);
	private readonly List<GeometryInstance3D> _weatherStaticMeshes = new(16);
	private readonly List<OmniLight3D> _warmMicroLights = new(10);
	private readonly List<float> _warmMicroLightBaseEnergies = new(10);

	// 方案 B 零汉字纯图标 3D 门头与条件式纯图形微标引用
	private Node3D? _radarDishPivot;
	private StandardMaterial3D? _radarRingMat;
	private StandardMaterial3D? _powerLightningMat;
	private Sprite3D? _storyIconPower;
	private Sprite3D? _storyIconPharmacy;
	private Sprite3D? _storyIconSupermarket;
	private Sprite3D? _storyIconWorkshop;
	private Sprite3D? _storyIconRadar;
	private bool _powerOutageActive;
	private float _powerOutageElapsedSec;
	private float _storyAnimClockSec;

	// V1 长焦防雾洗白 3D Diegetic 浮牌（SubViewport Once 按需重绘，仅 4 块零常驻开销）
	private DiegeticWorldBadge? _helipadBadge;
	private DiegeticWorldBadge? _supermarketBadge;
	private DiegeticWorldBadge? _shelterBadge;
	private DiegeticWorldBadge? _focusNpcBadge;
	private Font? _badgeFont;

	// 20Hz 物理步 → 60/120/144Hz 满帧率丝滑视觉插值快照（零 GC、零影响物理仿真确定性）
	private const int MaxInterpVehicles = 2048;
	private readonly float[] _prevVehX = new float[MaxInterpVehicles];
	private readonly float[] _prevVehZ = new float[MaxInterpVehicles];
	private readonly float[] _prevVehHx = new float[MaxInterpVehicles];
	private readonly float[] _prevVehHz = new float[MaxInterpVehicles];
	private readonly bool[] _prevVehInit = new bool[MaxInterpVehicles];

	private const int MaxInterpAgents = 4096;
	private readonly float[] _prevNpcX = new float[MaxInterpAgents];
	private readonly float[] _prevNpcZ = new float[MaxInterpAgents];
	private readonly bool[] _prevNpcInit = new bool[MaxInterpAgents];

	private readonly Dictionary<VehicleType, (MultiMeshInstance3D Mmi, bool IsCustom, Vector3 ScaleVec)> _vehiclePools = new();
	private readonly Dictionary<string, (MultiMeshInstance3D Mmi, bool IsCustom, Vector3 ScaleVec)> _vehicleModelPools = new(StringComparer.OrdinalIgnoreCase);
	private float _clock;

	public override void _Ready()
	{
		AutoLoadKenneyAssetsIfEmpty();

		_staticWorldRoot = new Node3D { Name = "StaticWorld" };
		AddChild(_staticWorldRoot);

		// V1/V2 共享地形 PBR、全域风化覆盖层、地质剖面裙边与半透明树脂海湾着色器
		var terrainShader = ResourceLoader.Load<Shader>("res://Shaders/battlefield_terrain_pbr.gdshader");
		if (terrainShader != null)
			_terrainShaderMat = new ShaderMaterial { Shader = terrainShader };
		var coverShader = ResourceLoader.Load<Shader>("res://Shaders/weathered_world_cover.gdshader");
		if (coverShader != null)
			_weatherOverlayMat = new ShaderMaterial { Shader = coverShader };
		var strataShader = ResourceLoader.Load<Shader>("res://Shaders/diorama_strata.gdshader");
		if (strataShader != null)
			_strataShaderMat = new ShaderMaterial { Shader = strataShader };
		var waterShader = ResourceLoader.Load<Shader>("res://Shaders/diorama_water.gdshader");
		if (waterShader != null)
		{
			_waterSurfaceMat = new ShaderMaterial { Shader = waterShader, RenderPriority = -2 };
			_waterSurfaceMat.SetShaderParameter("u_is_side_slice", 0.0f);
			_waterSideMat = new ShaderMaterial { Shader = waterShader, RenderPriority = -2 };
			_waterSideMat.SetShaderParameter("u_is_side_slice", 1.0f);
		}
		_waterSurfaceLiteMat = new StandardMaterial3D
		{
			AlbedoColor = new Color(0.20f, 0.56f, 0.54f),
			Roughness = 0.52f,
			Metallic = 0.0f
		};
		_waterSideLiteMat = new StandardMaterial3D
		{
			AlbedoColor = new Color(0.12f, 0.36f, 0.38f),
			Roughness = 0.58f,
			Metallic = 0.0f
		};
		var studioFloorShader = ResourceLoader.Load<Shader>("res://Shaders/studio_cyclorama_floor.gdshader");
		var defaultBg = new Color(MiniatureBattlefieldConfig.DefaultStudioBg.R, MiniatureBattlefieldConfig.DefaultStudioBg.G, MiniatureBattlefieldConfig.DefaultStudioBg.B);
		if (studioFloorShader != null)
		{
			_studioFloorShaderMat = new ShaderMaterial { Shader = studioFloorShader };
			_studioFloorShaderMat.SetShaderParameter("u_studio_color", defaultBg);
		}
		_studioFloorFallbackMat = new StandardMaterial3D
		{
			AlbedoColor = defaultBg,
			Roughness = 0.98f,
			Metallic = 0.0f
		};

		_badgeFont = new SystemFont
		{
			FontNames = new[] { "PingFang SC", "Microsoft YaHei UI", "Hiragino Sans GB", "Noto Sans CJK SC", "Segoe UI", "Arial" },
			Antialiasing = TextServer.FontAntialiasing.Gray,
			MultichannelSignedDistanceField = false
		};

		// 1. 动态道路压力热力覆盖条（略高于真实柏油路面，零 Z-Fighting）
		_roadHeatmapMmi = CreatePool(this, "RoadHeatmapOverlay", new BoxMesh { Size = new Vector3(1f, 0.08f, 1f) }, 512, useInstanceColor: true, unshaded: true, transparentAlpha: 0.62f);

		// 2. 四类基础兜底载具池 + 按具体车型型号（sedan / sedan-sports / taxi / suv / truck / ambulance / police / firetruck / van）精准 3D 模型渲染池
		InitVehiclePool(VehicleType.PrivateCar,      PrivateCarMesh,      new Vector3(1.9f, 1.4f, 4.1f), new Vector3(VehicleModelScale, VehicleModelScale, VehicleModelScale));
		InitVehiclePool(VehicleType.EvacuationBus,   EvacuationBusMesh,   new Vector3(2.5f, 2.7f, 7.6f), new Vector3(VehicleModelScale * 1.18f, VehicleModelScale * 1.25f, VehicleModelScale * 1.55f));
		InitVehiclePool(VehicleType.EmergencyRescue, EmergencyRescueMesh, new Vector3(2.3f, 2.5f, 5.4f), new Vector3(VehicleModelScale * 1.08f, VehicleModelScale * 1.08f, VehicleModelScale * 1.08f));
		InitVehiclePool(VehicleType.OffRoad,         OffRoadMesh,         new Vector3(2.1f, 1.8f, 4.4f), new Vector3(VehicleModelScale * 1.05f, VehicleModelScale * 1.08f, VehicleModelScale * 1.05f));
		InitDetailedVehicleModelPools();

		// 3. 升级版 GPU Shader 灾难特效管理器（摇曳火海、翻滚火光浓烟、爆炸火球/冲击波/火星/轨道光柱）
		_vfxManager = new DisasterVfxManager { Name = "DisasterVfxManager" };
		AddChild(_vfxManager);

		// 4. 意见领袖（KOL）3D 头顶旋转皇冠信标与脚底影响范围光环（按思想阵营着色，关闭雾效确保长焦锐利）
		var beaconMesh = new PrismMesh { Size = new Vector3(1.8f, 2.6f, 1.8f) };
		_kolBeaconMmi = CreatePool(this, "KolBeacons", beaconMesh, 32, useInstanceColor: true, unshaded: true, disableFog: true);
		_kolBeaconMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		var auraMesh = new TorusMesh { InnerRadius = 0.95f, OuterRadius = 1.0f, Rings = 24, RingSegments = 6 };
		_kolAuraMmi = CreatePool(this, "KolInfluenceAuras", auraMesh, 32, useInstanceColor: true, unshaded: true, transparentAlpha: 0.22f, disableFog: true);
		_kolAuraMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		// 4.5 NPC 自建郊区防空地堡 3D 可视化池（宽厚半埋加固装甲穹顶 + 地堡基座边界圈 + 顶部呼吸状态灯）
		var domeMesh = new CylinderMesh { TopRadius = 3.6f, BottomRadius = 5.4f, Height = 2.8f, RadialSegments = 12 };
		_shelterDomeMmi = CreatePool(this, "BuiltShelterDomes", domeMesh, 16, useInstanceColor: true, unshaded: false);
		RegisterWeatherTargetPool(_shelterDomeMmi);

		var shRingMesh = new TorusMesh { InnerRadius = 0.95f, OuterRadius = 1.0f, Rings = 28, RingSegments = 6 };
		_shelterRingMmi = CreatePool(this, "BuiltShelterRings", shRingMesh, 16, useInstanceColor: true, unshaded: true, transparentAlpha: 0.24f);
		_shelterRingMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		var shLightMesh = new SphereMesh { Radius = 0.65f, Height = 1.3f, RadialSegments = 8, Rings = 6 };
		_shelterBeaconMmi = CreatePool(this, "BuiltShelterBeacons", shLightMesh, 16, useInstanceColor: true, unshaded: true);
		_shelterBeaconMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		// 4.6 跨世代物理遗物废墟信标池（未发掘显示暗淡微光，本轮 NPC 实地发掘后点亮）
		var relicMesh = new CylinderMesh { TopRadius = 0.25f, BottomRadius = 0.72f, Height = 3.6f, RadialSegments = 6 };
		_relicBeaconMmi = CreatePool(this, "CivilizationRelicBeacons", relicMesh, 24, useInstanceColor: true, unshaded: true, transparentAlpha: 0.78f);
		_relicBeaconMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		var relicRingMesh = new TorusMesh { InnerRadius = 1.65f, OuterRadius = 1.95f, Rings = 20, RingSegments = 6 };
		_relicRingMmi = CreatePool(this, "CivilizationRelicRings", relicRingMesh, 24, useInstanceColor: true, unshaded: true, transparentAlpha: 0.28f);
		_relicRingMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		// 5. 选中 NPC 的高亮光环（收细收柔，标出当前主角而不抢戏）
		_selectionRing = new MeshInstance3D
		{
			Name = "SelectionRing",
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Mesh = new TorusMesh { InnerRadius = 1.15f, OuterRadius = 1.48f, Rings = 24, RingSegments = 8 },
			MaterialOverride = new StandardMaterial3D
			{
				AlbedoColor = new Color(0.24f, 0.88f, 1.0f, 0.78f),
				Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
				DisableFog = true
			}
		};
		AddChild(_selectionRing);

		// 6. 观察者剧透模式专用 3D 内奸追踪环与头顶暗红菱锥信标（默认 100% 隐藏，仅勾选“观察者透视身份”时可见）
		var sabRingMesh = new TorusMesh { InnerRadius = 2.25f, OuterRadius = 3.05f, Rings = 20, RingSegments = 8 };
		var sabRingMat = new StandardMaterial3D
		{
			AlbedoColor = new Color(1.0f, 0.16f, 0.34f, 0.94f),
			Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			DisableFog = true
		};
		var sabBeaconMesh = new PrismMesh { Size = new Vector3(2.2f, 3.2f, 2.2f) };
		var sabBeaconMat = new StandardMaterial3D
		{
			AlbedoColor = new Color(1.0f, 0.22f, 0.38f, 0.96f),
			Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			DisableFog = true
		};
		for (int i = 0; i < MaxSaboteurRevealSlots; i++)
		{
			var ring = new MeshInstance3D
			{
				Name = $"SaboteurRevealRing_{i}",
				Visible = false,
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				Mesh = sabRingMesh,
				MaterialOverride = sabRingMat
			};
			AddChild(ring);
			_saboteurRevealRings[i] = ring;

			var beacon = new MeshInstance3D
			{
				Name = $"SaboteurRevealBeacon_{i}",
				Visible = false,
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				Mesh = sabBeaconMesh,
				MaterialOverride = sabBeaconMat
			};
			AddChild(beacon);
			_saboteurRevealBeacons[i] = beacon;
		}

		// 7. V1 长焦防雾洗白 Diegetic 3D 浮牌（停机坪 / 超市低粮告警 / 主防空洞 / 焦点人物唯一名牌）
		var badgeShader = ResourceLoader.Load<Shader>("res://Shaders/diegetic_badge.gdshader");
		_helipadBadge = new DiegeticWorldBadge(this, "HelipadDiegeticBadge", badgeShader, _badgeFont, widthMeters: 16.5f, heightMeters: 3.9f, new Color(0.24f, 0.88f, 1.0f));
		_supermarketBadge = new DiegeticWorldBadge(this, "SupermarketDiegeticBadge", badgeShader, _badgeFont, widthMeters: 15.0f, heightMeters: 3.6f, new Color(1.0f, 0.72f, 0.22f));
		_shelterBadge = new DiegeticWorldBadge(this, "ShelterDiegeticBadge", badgeShader, _badgeFont, widthMeters: 13.5f, heightMeters: 3.4f, new Color(0.32f, 0.94f, 0.66f));
		_focusNpcBadge = new DiegeticWorldBadge(this, "FocusNpcDiegeticBadge", badgeShader, _badgeFont, widthMeters: 14.2f, heightMeters: 3.4f, new Color(0.26f, 0.88f, 1.0f));
		ApplyBiomeTheme(_activeBiomeTheme);
	}

	private void AutoLoadKenneyAssetsIfEmpty()
	{
		PrivateCarMesh      ??= GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/Cars/sedan.glb");
		EvacuationBusMesh   ??= GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/Cars/van.glb");
		EmergencyRescueMesh ??= GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/Cars/firetruck.glb");
		OffRoadMesh         ??= GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/Cars/suv.glb");

		TreeLargeMesh       ??= GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/CitySuburban/tree-large.glb");
		TreeSmallMesh       ??= GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/CitySuburban/tree-small.glb");

		if (SkyscraperMeshes.Count == 0)
		{
			string[] paths =
			{
				"res://Assets/Models/CityCommercial/building-skyscraper-a.glb",
				"res://Assets/Models/CityCommercial/building-skyscraper-b.glb",
				"res://Assets/Models/CityCommercial/building-skyscraper-c.glb",
				"res://Assets/Models/CityCommercial/building-skyscraper-d.glb",
				"res://Assets/Models/CityCommercial/building-skyscraper-e.glb"
			};
			foreach (string p in paths)
			{
				var m = GlbMeshExtractor.ExtractMergedMesh(p);
				if (m != null) SkyscraperMeshes.Add(m);
			}
		}

		if (CommercialMeshes.Count == 0)
		{
			string[] paths =
			{
				"res://Assets/Models/CityCommercial/building-a.glb",
				"res://Assets/Models/CityCommercial/building-b.glb",
				"res://Assets/Models/CityCommercial/building-c.glb",
				"res://Assets/Models/CityCommercial/building-d.glb",
				"res://Assets/Models/CityCommercial/building-e.glb",
				"res://Assets/Models/CityCommercial/building-f.glb",
				"res://Assets/Models/CityCommercial/building-g.glb",
				"res://Assets/Models/CityCommercial/building-h.glb"
			};
			foreach (string p in paths)
			{
				var m = GlbMeshExtractor.ExtractMergedMesh(p);
				if (m != null) CommercialMeshes.Add(m);
			}
		}

		if (SuburbBuildingMeshes.Count == 0)
		{
			string[] paths =
			{
				"res://Assets/Models/CitySuburban/building-type-a.glb",
				"res://Assets/Models/CitySuburban/building-type-b.glb",
				"res://Assets/Models/CitySuburban/building-type-c.glb",
				"res://Assets/Models/CitySuburban/building-type-d.glb",
				"res://Assets/Models/CitySuburban/building-type-e.glb",
				"res://Assets/Models/CitySuburban/building-type-f.glb",
				"res://Assets/Models/CitySuburban/building-type-g.glb",
				"res://Assets/Models/CitySuburban/building-type-h.glb"
			};
			foreach (string p in paths)
			{
				var m = GlbMeshExtractor.ExtractMergedMesh(p);
				if (m != null) SuburbBuildingMeshes.Add(m);
			}
		}

		_roadBeautifier.EnsureAssetsLoaded();
		GD.Print($"[WorldAndTrafficRenderer] Kenney 资产归一化加载完成: 摩天楼={SkyscraperMeshes.Count}, 商业={CommercialMeshes.Count}, 郊区={SuburbBuildingMeshes.Count}, 树={(TreeLargeMesh != null ? "已加载" : "兜底")}");
	}

	private void RegisterWeatherTargetPool(MultiMeshInstance3D mmi)
	{
		_weatherTargetPools.Add(mmi);
		if (_weatherOverlayMat != null)
			mmi.MaterialOverlay = _weatherOverlayMat;
	}

	private void InitVehiclePool(VehicleType type, Mesh? customMesh, Vector3 fallbackBoxSize, Vector3 customScale)
	{
		bool isCustom = customMesh != null;
		Mesh mesh = customMesh ?? new BoxMesh { Size = fallbackBoxSize };
		var mmi = CreatePool(this, $"Vehicles_{type}", mesh, 600, useInstanceColor: !isCustom);
		RegisterWeatherTargetPool(mmi);
		_vehiclePools[type] = (mmi, isCustom, isCustom ? customScale : Vector3.One);
	}

	private void InitDetailedVehicleModelPools()
	{
		var modelDefs = new (string ModelId, string GlbPath, Vector3 Scale)[]
		{
			("sedan",        "res://Assets/Models/Cars/sedan.glb",        new Vector3(VehicleModelScale, VehicleModelScale, VehicleModelScale)),
			("sedan-sports", "res://Assets/Models/Cars/sedan-sports.glb", new Vector3(VehicleModelScale, VehicleModelScale, VehicleModelScale)),
			("taxi",         "res://Assets/Models/Cars/taxi.glb",         new Vector3(VehicleModelScale, VehicleModelScale, VehicleModelScale)),
			("suv",          "res://Assets/Models/Cars/suv.glb",          new Vector3(VehicleModelScale * 1.05f, VehicleModelScale * 1.08f, VehicleModelScale * 1.05f)),
			("truck",        "res://Assets/Models/Cars/truck.glb",        new Vector3(VehicleModelScale * 1.12f, VehicleModelScale * 1.15f, VehicleModelScale * 1.18f)),
			("ambulance",    "res://Assets/Models/Cars/ambulance.glb",    new Vector3(VehicleModelScale * 1.08f, VehicleModelScale * 1.10f, VehicleModelScale * 1.12f)),
			("police",       "res://Assets/Models/Cars/police.glb",       new Vector3(VehicleModelScale, VehicleModelScale, VehicleModelScale)),
			("firetruck",    "res://Assets/Models/Cars/firetruck.glb",    new Vector3(VehicleModelScale * 1.10f, VehicleModelScale * 1.12f, VehicleModelScale * 1.15f)),
			("van",          "res://Assets/Models/Cars/van.glb",          new Vector3(VehicleModelScale * 1.15f, VehicleModelScale * 1.18f, VehicleModelScale * 1.32f))
		};

		foreach (var def in modelDefs)
		{
			var mesh = GlbMeshExtractor.ExtractMergedMesh(def.GlbPath);
			if (mesh == null) continue;
			var mmi = CreatePool(this, $"VehiclesModel_{def.ModelId}", mesh, 256, useInstanceColor: false);
			RegisterWeatherTargetPool(mmi);
			_vehicleModelPools[def.ModelId] = (mmi, true, def.Scale);
		}
	}

	private static MultiMeshInstance3D CreatePool(
		Node parent,
		string name,
		Mesh mesh,
		int maxCount,
		bool useInstanceColor,
		bool unshaded = false,
		float transparentAlpha = 1.0f,
		bool disableFog = false)
	{
		var mmi = new MultiMeshInstance3D { Name = name };
		if (useInstanceColor)
		{
			var mat = new StandardMaterial3D
			{
				VertexColorUseAsAlbedo = true,
				Roughness = 0.80f,
				DisableFog = disableFog
			};
			if (unshaded) mat.ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded;
			if (transparentAlpha < 0.99f)
			{
				mat.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
				mat.AlbedoColor = new Color(1, 1, 1, transparentAlpha);
			}
			mmi.MaterialOverride = mat;
		}

		var mm = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = useInstanceColor,
			InstanceCount = maxCount,
			VisibleInstanceCount = 0,
			Mesh = mesh
		};
		mmi.Multimesh = mm;
		parent.AddChild(mmi);
		return mmi;
	}

	/// <summary>
	/// 统一应用 V1 微缩战场全域色系（地形 PBR + 道路路缘/建筑屋顶/车辆/树木世界空间积雪积沙风化层 + 大气光色）
	/// </summary>
	public void ApplyBiomeTheme(BiomeThemeProfile theme)
	{
		_activeBiomeTheme = theme;
		if (_terrainShaderMat != null)
		{
			_terrainShaderMat.SetShaderParameter("u_ground_a", new Color(theme.GroundBaseA.R, theme.GroundBaseA.G, theme.GroundBaseA.B));
			_terrainShaderMat.SetShaderParameter("u_ground_b", new Color(theme.GroundBaseB.R, theme.GroundBaseB.G, theme.GroundBaseB.B));
			_terrainShaderMat.SetShaderParameter("u_cover_color", new Color(theme.CoverColor.R, theme.CoverColor.G, theme.CoverColor.B));
			_terrainShaderMat.SetShaderParameter("u_cover_amount", theme.WorldCoverAmount);
			_terrainShaderMat.SetShaderParameter("u_desat", theme.DesaturationAmount);
			_terrainShaderMat.SetShaderParameter("u_weather_tint", new Color(theme.WeatherTint.R, theme.WeatherTint.G, theme.WeatherTint.B));
			_terrainShaderMat.SetShaderParameter("u_tint_strength", theme.WeatherTintStrength);
		}
		if (_weatherOverlayMat != null)
		{
			_weatherOverlayMat.SetShaderParameter("u_cover_color", new Color(theme.CoverColor.R, theme.CoverColor.G, theme.CoverColor.B));
			_weatherOverlayMat.SetShaderParameter("u_cover_amount", theme.WorldCoverAmount * 0.92f);
			_weatherOverlayMat.SetShaderParameter("u_weather_tint", new Color(theme.WeatherTint.R, theme.WeatherTint.G, theme.WeatherTint.B));
			// 低饱和度风化薄罩：把鲜艳塑料玩具色柔化 25%~35% 并统一至当前气候色调
			_weatherOverlayMat.SetShaderParameter("u_wash_alpha", Math.Clamp(theme.DesaturationAmount * 0.48f, 0.08f, 0.24f));
		}

		_roadBeautifier.ApplyWeatherOverlay(_weatherOverlayMat);
		for (int i = 0; i < _weatherTargetPools.Count; i++)
		{
			var mmi = _weatherTargetPools[i];
			if (GodotObject.IsInstanceValid(mmi))
				mmi.MaterialOverlay = _weatherOverlayMat;
		}
		for (int i = 0; i < _weatherStaticMeshes.Count; i++)
		{
			var g = _weatherStaticMeshes[i];
			if (GodotObject.IsInstanceValid(g))
				g.MaterialOverlay = _weatherOverlayMat;
		}
		var defaultBg = new Color(MiniatureBattlefieldConfig.DefaultStudioBg.R, MiniatureBattlefieldConfig.DefaultStudioBg.G, MiniatureBattlefieldConfig.DefaultStudioBg.B);
		_studioFloorShaderMat?.SetShaderParameter("u_studio_color", defaultBg);
		if (_studioFloorFallbackMat != null)
			_studioFloorFallbackMat.AlbedoColor = defaultBg;
		if (_strataShaderMat != null)
		{
			Color top = theme.Kind == BiomeThemeKind.BlizzardSnow
				? new Color(0.84f, 0.87f, 0.90f)
				: new Color(0.76f, 0.62f, 0.44f);
			Color mid = theme.Kind == BiomeThemeKind.BlizzardSnow
				? new Color(0.46f, 0.50f, 0.56f)
				: new Color(0.49f, 0.35f, 0.25f);
			_strataShaderMat.SetShaderParameter("u_layer_top", top);
			_strataShaderMat.SetShaderParameter("u_layer_mid", mid);
		}
		_vfxManager?.ApplyBiomeTheme(theme);
	}

	/// <summary>
	/// 严格依据 Core.Simulation.CityLayout 构建 V2 背山面海立体微缩沙盘（切面底座 + 影棚接影底板 + 树脂海湾 + 低模岩群 + 生活气道具）
	/// </summary>
	public void RebuildStaticWorld(SimulationEngine engine)
	{
		foreach (Node child in _staticWorldRoot.GetChildren())
			child.QueueFree();
		_weatherStaticMeshes.Clear();
		_weatherTargetPools.RemoveAll(p => !GodotObject.IsInstanceValid(p));
		_warmMicroLights.Clear();
		_warmMicroLightBaseEnergies.Clear();
		_radarDishPivot = null;
		_radarRingMat = null;
		_powerLightningMat = null;
		_storyIconPower = null;
		_storyIconPharmacy = null;
		_storyIconSupermarket = null;
		_storyIconWorkshop = null;
		_storyIconRadar = null;
		_powerOutageActive = false;
		_powerOutageElapsedSec = 0f;
		_storyAnimClockSec = 0f;
		_waterSurfaceNode = null;
		_waterSlicesNode = null;
		_studioFloorNode = null;
		_curWaterLevel = 0f;
		_curIceAmount = 0f;
		_curDisasterSeverity = 0f;

		_vfxManager?.ResetAll();

		var layout = engine.Layout;
		var biomeTheme = MiniatureBattlefieldConfig.ResolveBiomeTheme(engine.Disasters);

		BuildTerrainMesh(layout);
		BuildDioramaSlabAndStudioBackdrop(layout);
		BuildResinBayAndCoastalProps(layout);
		BuildStaticRoadNetwork(layout);
		BuildLayoutBuildings(layout);
		BuildTrees(layout);
		BuildDioramaRocksAndCampProps(layout);
		BuildLandmarkMarkers(layout);
		BuildCompassBoundaryMarkers(layout);
		BuildEvacuationHelipad(engine);
		BuildHelipadCommTower(layout);
		ApplyBiomeTheme(biomeTheme);
	}

	private void BuildTerrainMesh(CityLayout layout)
	{
		float span = layout.MapSize * 1.18f;
		// 加密地形网格（单元严格 <= 4.5m，中小城市约 4.1~4.3m），彻底消除贴路压平时的三角面锯齿与硬折面！
		int gridN = Math.Clamp((int)MathF.Ceiling(span / 4.2f), 148, 280);
		float halfSpan = span * 0.5f;
		float step = span / gridN;

		var heights = new float[(gridN + 1) * (gridN + 1)];
		var colors = new Color[(gridN + 1) * (gridN + 1)];

		for (int iz = 0; iz <= gridN; iz++)
		{
			float wz = -halfSpan + iz * step;
			for (int ix = 0; ix <= gridN; ix++)
			{
				float wx = -halfSpan + ix * step;
				int idx = iz * (gridN + 1) + ix;
				float h = layout.SampleTerrainHeight(wx, wz);
				heights[idx] = h;
				colors[idx] = PickTerrainColor(layout, wx, wz, h);
			}
		}

		var st = new SurfaceTool();
		st.Begin(Mesh.PrimitiveType.Triangles);

		for (int iz = 0; iz < gridN; iz++)
		{
			float z0 = -halfSpan + iz * step;
			float z1 = z0 + step;
			for (int ix = 0; ix < gridN; ix++)
			{
				float x0 = -halfSpan + ix * step;
				float x1 = x0 + step;

				int i00 = iz * (gridN + 1) + ix;
				int i10 = iz * (gridN + 1) + (ix + 1);
				int i01 = (iz + 1) * (gridN + 1) + ix;
				int i11 = (iz + 1) * (gridN + 1) + (ix + 1);

				Vector3 p00 = new(x0, heights[i00], z0);
				Vector3 p10 = new(x1, heights[i10], z0);
				Vector3 p01 = new(x0, heights[i01], z1);
				Vector3 p11 = new(x1, heights[i11], z1);

				// 三角形 1
				st.SetColor(colors[i00]); st.AddVertex(p00);
				st.SetColor(colors[i10]); st.AddVertex(p10);
				st.SetColor(colors[i11]); st.AddVertex(p11);

				// 三角形 2
				st.SetColor(colors[i00]); st.AddVertex(p00);
				st.SetColor(colors[i11]); st.AddVertex(p11);
				st.SetColor(colors[i01]); st.AddVertex(p01);
			}
		}

		st.GenerateNormals();
		var terrainMesh = st.Commit();

		var terrainInstance = new MeshInstance3D
		{
			Name = "ProceduralTerrain",
			Mesh = terrainMesh,
			MaterialOverride = _terrainShaderMat ?? (Material)new StandardMaterial3D
			{
				VertexColorUseAsAlbedo = true,
				Roughness = 0.95f
			}
		};
		_staticWorldRoot.AddChild(terrainInstance);
	}

	private static Color PickTerrainColor(CityLayout layout, float wx, float wz, float h)
	{
		// 0. 东南沙滩斜坡与海底卵石渐变（清晰区分陆地→金黄干沙→湿沙→青褐海床！）
		float coastDist = layout.SampleSignedCoastDistance(wx, wz);
		if (wx > 20f && wz > 20f && coastDist > -42f)
		{
			if (h < -0.25f)
			{
				float bedT = Math.Clamp((-h - 0.25f) / 10.5f, 0f, 1f);
				return new Color(0.72f, 0.62f, 0.44f).Lerp(new Color(0.24f, 0.32f, 0.28f), bedT);
			}
			float sandBlend = Math.Clamp((coastDist + 42f) / 48f, 0f, 1f);
			Color warmSand = new Color(0.84f, 0.70f, 0.50f);
			Color townGrass = new Color(0.42f, 0.48f, 0.30f);
			return townGrass.Lerp(warmSand, sandBlend * sandBlend * (3f - 2f * sandBlend));
		}

		ZoneType zone = layout.ClassifyZone(wx, wz);
		if (zone == ZoneType.CentralPark)
			return new Color(0.36f, 0.50f, 0.28f);
		if (zone == ZoneType.UrbanCore)
			return new Color(0.48f, 0.46f, 0.40f); // 柔和暖沙土底，消除死灰棋盘感

		// 柔和低频暖橄榄草坪与西北暖棕岩壁
		float wave = 0.5f + 0.5f * MathF.Sin(wx * 0.022f) * MathF.Cos(wz * 0.022f);
		Color lushGrass = new Color(0.38f, 0.47f, 0.28f).Lerp(new Color(0.48f, 0.52f, 0.30f), wave);
		Color warmSoil = new Color(0.58f, 0.46f, 0.34f);
		Color rockCliff = new Color(0.62f, 0.47f, 0.36f);

		if (h <= 6.5f)
		{
			float t = Math.Clamp(h / 6.5f, 0f, 1f);
			return lushGrass.Lerp(warmSoil, t * 0.35f);
		}
		if (h < 18.0f)
		{
			float t = Math.Clamp((h - 6.5f) / 11.5f, 0f, 1f);
			return lushGrass.Lerp(rockCliff, t * 0.72f);
		}
		float peakT = Math.Clamp((h - 18.0f) / 18.0f, 0f, 1f);
		return rockCliff.Lerp(new Color(0.70f, 0.56f, 0.44f), peakT);
	}

	/// <summary>
	/// V2 方形微缩沙盘封闭地质剖面裙边（延伸至 Y = -28m）+ 超大哑光接影摄影棚底板（Y = -28.2m）
	/// </summary>
	private void BuildDioramaSlabAndStudioBackdrop(CityLayout layout)
	{
		float span = layout.MapSize * 1.18f;
		float halfSpan = span * 0.5f;
		const int segs = 128;
		float step = span / segs;
		float bottomY = CityLayout.DioramaSkirtBottomY;

		var st = new SurfaceTool();
		st.Begin(Mesh.PrimitiveType.Triangles);

		void AddSkirtSide(Func<int, (float X, float Z)> posFn)
		{
			for (int i = 0; i < segs; i++)
			{
				var (x0, z0) = posFn(i);
				var (x1, z1) = posFn(i + 1);
				float y0 = layout.SampleTerrainHeight(x0, z0);
				float y1 = layout.SampleTerrainHeight(x1, z1);

				Vector3 top0 = new(x0, y0, z0);
				Vector3 top1 = new(x1, y1, z1);
				Vector3 bot0 = new(x0, bottomY, z0);
				Vector3 bot1 = new(x1, bottomY, z1);

				// Godot 4 顺时针正面规则（CW）：从外侧看 top0->top1->bot0 与 top1->bot1->bot0 法线严格朝外！
				st.AddVertex(top0); st.AddVertex(top1); st.AddVertex(bot0);
				st.AddVertex(top1); st.AddVertex(bot1); st.AddVertex(bot0);
			}
		}

		// 南边 (+Z, 西->东), 东边 (+X, 南->北), 北边 (-Z, 东->西), 西边 (-X, 北->南)
		AddSkirtSide(i => (-halfSpan + i * step, halfSpan));
		AddSkirtSide(i => (halfSpan, halfSpan - i * step));
		AddSkirtSide(i => (halfSpan - i * step, -halfSpan));
		AddSkirtSide(i => (-halfSpan, -halfSpan + i * step));

		st.GenerateNormals();
		_staticWorldRoot.AddChild(new MeshInstance3D
		{
			Name = "DioramaStrataSkirt",
			Mesh = st.Commit(),
			MaterialOverride = _strataShaderMat ?? (Material)new StandardMaterial3D { AlbedoColor = new Color(0.45f, 0.32f, 0.23f), Roughness = 0.92f }
		});

		// 超大哑光无缝接影底板：核心区完整接住整块方形沙盘斜影，外圈径向平滑渐隐融入 WorldEnvironment 背景色
		_studioFloorNode = new MeshInstance3D
		{
			Name = "StudioCycloramaFloor",
			Position = new Vector3(0f, bottomY - 0.2f, 0f),
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Mesh = new PlaneMesh { Size = new Vector2(4200f, 4200f) },
			MaterialOverride = (!_cloudCpuLite && _studioFloorShaderMat != null)
				? (Material)_studioFloorShaderMat
				: _studioFloorFallbackMat
		};
		_staticWorldRoot.AddChild(_studioFloorNode);
	}

	/// <summary>
	/// V2 东南半透明树脂切面海湾（顶面 + 东/南外缘垂直封闭树脂水体切面 + 木栈道码头 + 海底礁石与水草）
	/// </summary>
	private void BuildResinBayAndCoastalProps(CityLayout layout)
	{
		float span = layout.MapSize * 1.18f;
		float halfSpan = span * 0.5f;
		const int gridN = 64;
		float startX = 0f;
		float startZ = 0f;
		float stepX = halfSpan / gridN;
		float stepZ = halfSpan / gridN;

		// 1. 海湾顶面水平网格（仅在海岸线附近及海域生成，避免多余遮挡）
		var wst = new SurfaceTool();
		wst.Begin(Mesh.PrimitiveType.Triangles);
		for (int iz = 0; iz < gridN; iz++)
		{
			float z0 = startZ + iz * stepZ;
			float z1 = z0 + stepZ;
			for (int ix = 0; ix < gridN; ix++)
			{
				float x0 = startX + ix * stepX;
				float x1 = x0 + stepX;
				if (layout.SampleSignedCoastDistance(x1, z1) < -18f) continue;

				Vector3 p00 = new(x0, CityLayout.SeaLevelBaseY, z0);
				Vector3 p10 = new(x1, CityLayout.SeaLevelBaseY, z0);
				Vector3 p01 = new(x0, CityLayout.SeaLevelBaseY, z1);
				Vector3 p11 = new(x1, CityLayout.SeaLevelBaseY, z1);

				wst.AddVertex(p00); wst.AddVertex(p10); wst.AddVertex(p11);
				wst.AddVertex(p00); wst.AddVertex(p11); wst.AddVertex(p01);
			}
		}
		wst.GenerateNormals();
		_waterSurfaceNode = new MeshInstance3D
		{
			Name = "ResinBayWaterSurface",
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Mesh = wst.Commit(),
			MaterialOverride = _cloudCpuLite ? (Material?)_waterSurfaceLiteMat : _waterSurfaceMat
		};
		_staticWorldRoot.AddChild(_waterSurfaceNode);

		// 2. 外缘垂直半透明树脂切面（沿东边 x = halfSpan 与南边 z = halfSpan 封闭海床至海面；CW 顺时针外向绕序）
		var sst = new SurfaceTool();
		sst.Begin(Mesh.PrimitiveType.Triangles);
		void AddWaterSliceEdge(Func<int, (float X, float Z)> posFn)
		{
			for (int i = 0; i < gridN; i++)
			{
				var (x0, z0) = posFn(i);
				var (x1, z1) = posFn(i + 1);
				float bed0 = layout.SampleTerrainHeight(x0, z0);
				float bed1 = layout.SampleTerrainHeight(x1, z1);
				if (bed0 >= CityLayout.SeaLevelBaseY - 0.05f && bed1 >= CityLayout.SeaLevelBaseY - 0.05f) continue;
				float top0 = CityLayout.SeaLevelBaseY + 0.02f;
				float top1 = CityLayout.SeaLevelBaseY + 0.02f;
				Vector3 v0 = new(x0, top0, z0);
				Vector3 v1 = new(x1, top1, z1);
				Vector3 b0 = new(x0, MathF.Min(bed0, top0), z0);
				Vector3 b1 = new(x1, MathF.Min(bed1, top1), z1);
				sst.AddVertex(v0); sst.AddVertex(v1); sst.AddVertex(b0);
				sst.AddVertex(v1); sst.AddVertex(b1); sst.AddVertex(b0);
			}
		}
		AddWaterSliceEdge(i => (halfSpan, halfSpan - i * stepZ));
		AddWaterSliceEdge(i => (i * stepX, halfSpan));
		sst.GenerateNormals();
		_waterSlicesNode = new MeshInstance3D
		{
			Name = "ResinBayWaterSlices",
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Mesh = sst.Commit(),
			MaterialOverride = _cloudCpuLite ? (Material?)_waterSideLiteMat : _waterSideMat
		};
		_staticWorldRoot.AddChild(_waterSlicesNode);

		// 3. 伸入东南海湾的木栈道码头
		float pierX = halfSpan * 0.56f;
		float pierZ = halfSpan * 0.56f;
		// 沿着 (+1, +1) 对角线微调锚定在海岸线恰好入海处
		for (int s = 0; s < 20; s++)
		{
			float cd = layout.SampleSignedCoastDistance(pierX, pierZ);
			if (MathF.Abs(cd) < 4f) break;
			pierX -= cd * 0.35f;
			pierZ -= cd * 0.35f;
		}
		var pierRoot = new Node3D
		{
			Name = "CoastalWoodenPier",
			Position = new Vector3(pierX, 0.72f, pierZ),
			Rotation = new Vector3(0f, -MathF.PI * 0.25f, 0f)
		};
		_staticWorldRoot.AddChild(pierRoot);
		var woodMat = new StandardMaterial3D { AlbedoColor = new Color(0.46f, 0.32f, 0.22f), Roughness = 0.90f };
		var deckMat = new StandardMaterial3D { AlbedoColor = new Color(0.56f, 0.40f, 0.26f), Roughness = 0.88f };
		pierRoot.AddChild(new MeshInstance3D
		{
			Position = new Vector3(0f, 0.15f, 16f),
			Mesh = new BoxMesh { Size = new Vector3(4.6f, 0.45f, 38f) },
			MaterialOverride = deckMat
		});
		for (int p = 0; p < 5; p++)
		{
			float pz = 4f + p * 7.5f;
			foreach (float px in new[] { -1.9f, 1.9f })
			{
				pierRoot.AddChild(new MeshInstance3D
				{
					Position = new Vector3(px, -3.2f, pz),
					Mesh = new CylinderMesh { TopRadius = 0.32f, BottomRadius = 0.36f, Height = 7.4f, RadialSegments = 8 },
					MaterialOverride = woodMat
				});
			}
		}

		// 4. 海底与岸线礁石 + 深绿水草斑块（在透明树脂水体下清晰可见）
		var rng = new Random(0x5EA11);
		var boulderMesh = CreateLowPolyRockMesh();
		var rockMat = new StandardMaterial3D { AlbedoColor = new Color(0.32f, 0.34f, 0.33f), Roughness = 0.92f };
		var kelpMat = new StandardMaterial3D { AlbedoColor = new Color(0.14f, 0.32f, 0.20f), Roughness = 0.90f };
		var reefTransforms = new List<Transform3D>(40);
		var kelpTransforms = new List<Transform3D>(36);

		for (int i = 0; i < 60; i++)
		{
			float rx = 60f + (float)rng.NextDouble() * (halfSpan - 72f);
			float rz = 60f + (float)rng.NextDouble() * (halfSpan - 72f);
			float cd = layout.SampleSignedCoastDistance(rx, rz);
			if (cd < -6f) continue;
			float bedY = layout.SampleTerrainHeight(rx, rz);
			float sc = 2.6f + (float)rng.NextDouble() * 5.8f;
			if (reefTransforms.Count < 32)
			{
				reefTransforms.Add(new Transform3D(
					Basis.FromEuler(new Vector3(0f, (float)rng.NextDouble() * 6.28f, 0f)).Scaled(new Vector3(sc, sc * 0.58f, sc * 0.85f)),
					new Vector3(rx, bedY + sc * 0.14f, rz)));
			}
			if (bedY < -1.0f && kelpTransforms.Count < 30)
			{
				float ks = 2.0f + (float)rng.NextDouble() * 3.5f;
				kelpTransforms.Add(new Transform3D(
					Basis.Identity.Scaled(new Vector3(ks, ks * 0.65f, ks)),
					new Vector3(rx + 2.5f, bedY + ks * 0.22f, rz - 2.0f)));
			}
		}

		SpawnStaticPropBatch("SeafloorReefs", boulderMesh, reefTransforms, rockMat, castShadow: true);
		SpawnStaticPropBatch("SeafloorKelp", new SphereMesh { Radius = 0.8f, RadialSegments = 7, Rings = 5 }, kelpTransforms, kelpMat, castShadow: false);
	}

	/// <summary>
	/// V2 西北/东北低模暖岩巨石群 + 城镇-沙滩过渡沙袋工事 + 应急黄/绿救灾帐篷 + 暖光篝火指挥点 + 车辙土路 + 7 盏暖橙点光
	/// </summary>
	private void BuildDioramaRocksAndCampProps(CityLayout layout)
	{
		var rng = new Random(0xC11FF);
		var rockMesh = CreateLowPolyRockMesh();
		var warmRockMat = new StandardMaterial3D { AlbedoColor = new Color(0.64f, 0.46f, 0.35f), Roughness = 0.91f, Metallic = 0.0f };
		var rockList = new List<Transform3D>(72);

		// A. 西北/正北圆润巨石山壁群
		for (int i = 0; i < 42; i++)
		{
			float rx = -layout.HalfSize * 0.98f + (float)rng.NextDouble() * layout.HalfSize * 1.15f;
			float rz = -layout.HalfSize * 0.98f + (float)rng.NextDouble() * (layout.HalfSize * 0.62f);
			if (layout.IsNearAnyRoad(rx, rz, extraPadding: 9f)) continue;
			if (layout.IsInsideAnyBuilding(rx, rz, padding: 8f)) continue;
			float h = layout.SampleTerrainHeight(rx, rz);
			if (h < 3.5f) continue;
			float sx = 10f + (float)rng.NextDouble() * 14f;
			float sy = 8f + (float)rng.NextDouble() * 14f;
			float sz = 9f + (float)rng.NextDouble() * 13f;
			rockList.Add(new Transform3D(
				Basis.FromEuler(new Vector3((float)(rng.NextDouble() - 0.5) * 0.25f, (float)rng.NextDouble() * 6.28f, (float)(rng.NextDouble() - 0.5) * 0.25f)).Scaled(new Vector3(sx, sy, sz)),
				new Vector3(rx, h + sy * 0.16f, rz)));
		}

		// B. 东北高台岩石岬角裙石（托起 +9.5m 停机坪高台边缘）
		for (int i = 0; i < 16; i++)
		{
			float ang = (i / 16f) * MathF.PI * 2f;
			float rad = 22.5f + (float)rng.NextDouble() * 5.0f;
			float rx = layout.HelipadPoint.X + MathF.Cos(ang) * rad;
			float rz = layout.HelipadPoint.Z + MathF.Sin(ang) * rad;
			if (rx < layout.HelipadPoint.X - 15f && MathF.Abs(rz - layout.HelipadPoint.Z) < 12f) continue; // 留出西侧连接斜坡通道
			float h = layout.SampleTerrainHeight(rx, rz);
			float sc = 5.5f + (float)rng.NextDouble() * 4.5f;
			rockList.Add(new Transform3D(
				Basis.FromEuler(new Vector3(0f, (float)rng.NextDouble() * 6.28f, 0f)).Scaled(new Vector3(sc * 1.1f, sc * 1.35f, sc)),
				new Vector3(rx, h - sc * 0.10f, rz)));
		}
		SpawnStaticPropBatch("DioramaLowPolyRocks", rockMesh, rockList, warmRockMat, castShadow: true);

		// C. 城镇与沙滩交界过渡带：沙袋防波工事 + 黄/绿救灾帐篷 + 暖光篝火指挥点 + 车辙土路
		float campX = layout.BeltwayRadiusX + 18f;
		float campZ = layout.BeltwayRadiusZ - 6f;
		float campY = layout.SampleTerrainHeight(campX, campZ);

		var tentYellowMat = new StandardMaterial3D { AlbedoColor = new Color(0.84f, 0.66f, 0.24f), Roughness = 0.88f };
		var tentGreenMat = new StandardMaterial3D { AlbedoColor = new Color(0.28f, 0.44f, 0.28f), Roughness = 0.88f };
		var sandbagMat = new StandardMaterial3D { AlbedoColor = new Color(0.74f, 0.62f, 0.44f), Roughness = 0.94f };
		var dirtTrackMat = new StandardMaterial3D { AlbedoColor = new Color(0.68f, 0.54f, 0.36f), Roughness = 0.95f };

		void AddTent(float tx, float tz, float rotY, Material mat)
		{
			float ty = layout.SampleTerrainHeight(tx, tz);
			_staticWorldRoot.AddChild(new MeshInstance3D
			{
				Position = new Vector3(tx, ty + 1.85f, tz),
				Rotation = new Vector3(0f, rotY, 0f),
				Mesh = new PrismMesh { Size = new Vector3(6.8f, 3.8f, 9.2f) },
				MaterialOverride = mat
			});
		}
		AddTent(campX, campZ, 0.42f, tentYellowMat);
		AddTent(campX + 12f, campZ + 9f, -0.35f, tentGreenMat);
		AddTent(layout.CentralParkCenter.X - 18f, layout.CentralParkCenter.Z + 18f, 0.15f, tentYellowMat);

		// 沙袋半圆防线
		var bagList = new List<Transform3D>(18);
		for (int b = 0; b < 14; b++)
		{
			float ang = -0.35f + b * 0.14f;
			float bx = campX + 18f + MathF.Cos(ang) * 18f;
			float bz = campZ + 14f + MathF.Sin(ang) * 18f;
			float by = layout.SampleTerrainHeight(bx, bz);
			bagList.Add(new Transform3D(
				Basis.FromEuler(new Vector3(0f, -ang, 0f)).Scaled(new Vector3(1.8f, 1.1f, 3.8f)),
				new Vector3(bx, by + 0.52f, bz)));
		}
		SpawnStaticPropBatch("CoastalSandbagLine", new BoxMesh { Size = Vector3.One }, bagList, sandbagMat, castShadow: true);

		// 延伸至沙滩的弧形车辙土路
		var trackList = new List<Transform3D>(16);
		for (int t = 0; t < 12; t++)
		{
			float u = t / 11f;
			float tx = layout.BeltwayRadiusX + u * 64f;
			float tz = layout.BeltwayRadiusZ - 14f + u * 54f + MathF.Sin(u * 2.8f) * 8f;
			float ty = layout.SampleTerrainHeight(tx, tz);
			trackList.Add(new Transform3D(
				Basis.FromEuler(new Vector3(0f, -0.65f, 0f)).Scaled(new Vector3(3.2f, 0.08f, 7.6f)),
				new Vector3(tx, ty + 0.06f, tz)));
		}
		SpawnStaticPropBatch("BeachTireTracks", new BoxMesh { Size = Vector3.One }, trackList, dirtTrackMat, castShadow: false);

		// 篝火指挥点（自发光炽芯 + 暖橙 OmniLight3D）
		float fireX = layout.CentralParkCenter.X + 18f;
		float fireZ = layout.CentralParkCenter.Z + 16f;
		float fireY = layout.SampleTerrainHeight(fireX, fireZ);
		_staticWorldRoot.AddChild(new MeshInstance3D
		{
			Position = new Vector3(fireX, fireY + 0.65f, fireZ),
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Mesh = new SphereMesh { Radius = 1.15f, Height = 2.0f, RadialSegments = 8, Rings = 6 },
			MaterialOverride = new StandardMaterial3D
			{
				AlbedoColor = new Color(1.0f, 0.58f, 0.16f),
				EmissionEnabled = true,
				Emission = new Color(1.0f, 0.50f, 0.12f),
				EmissionEnergyMultiplier = 3.2f,
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
			}
		});

		// D. 7 盏无阴影短半径暖橙色微缩点光（--cloud-cpu-lite 自动隐藏降级为纯自发光）
		(float X, float Y, float Z, float Range, float Energy)[] microLights =
		{
			(fireX, fireY + 3.2f, fireZ, 34f, 3.6f),                                              // 中心广场篝火
			(campX + 6f, campY + 3.6f, campZ + 4f, 32f, 2.8f),                                     // 沙滩救灾营地帐篷
			(layout.HelipadPoint.X, layout.HelipadBaseY + 6.5f, layout.HelipadPoint.Z, 40f, 2.6f), // 东北高台停机坪
			(0f, 4.5f, layout.UrbanCenterZ - 42f, 30f, 2.2f),                                      // 北主干道口路灯
			(-layout.BeltwayRadiusX * 0.5f, 4.5f, layout.UrbanCenterZ + 42f, 30f, 2.0f),           // 西南街区暖灯
			(layout.SafeZoneCamps.Count > 0 ? layout.SafeZoneCamps[0].X + 18f : -80f, layout.SafeCampPlateauY + 4.5f, layout.SafeZoneCamps.Count > 0 ? layout.SafeZoneCamps[0].Z - 18f : -180f, 32f, 2.4f), // 山腰木屋
			(layout.SupermarketPoint.X, 4.5f, layout.SupermarketPoint.Z + 12f, 30f, 2.2f)          // 东区超市暖灯
		};
		for (int i = 0; i < microLights.Length; i++)
		{
			var ml = microLights[i];
			var omni = new OmniLight3D
			{
				Name = $"WarmMicroLight_{i}",
				Visible = !_cloudCpuLite,
				Position = new Vector3(ml.X, ml.Y, ml.Z),
				LightColor = new Color(1.0f, 0.64f, 0.28f),
				LightEnergy = ml.Energy,
				OmniRange = ml.Range,
				OmniAttenuation = 1.6f,
				ShadowEnabled = false
			};
			_staticWorldRoot.AddChild(omni);
			_warmMicroLights.Add(omni);
			_warmMicroLightBaseEnergies.Add(ml.Energy);
		}
	}

	/// <summary>
	/// 在东北高台岬角停机坪旁建造醒目的红白微缩通讯铁塔（呼应参考图右上角剪影）
	/// </summary>
	private void BuildHelipadCommTower(CityLayout layout)
	{
		float tx = layout.HelipadPoint.X + 15.5f;
		float tz = layout.HelipadPoint.Z - 11.5f;
		var towerRoot = new Node3D
		{
			Name = "HelipadCommTower",
			Position = new Vector3(tx, layout.HelipadBaseY, tz)
		};
		_staticWorldRoot.AddChild(towerRoot);

		var redMat = new StandardMaterial3D { AlbedoColor = new Color(0.76f, 0.24f, 0.18f), Roughness = 0.80f };
		var whiteMat = new StandardMaterial3D { AlbedoColor = new Color(0.90f, 0.86f, 0.80f), Roughness = 0.84f };
		towerRoot.AddChild(new MeshInstance3D { Position = new Vector3(0f, 6.0f, 0f), Mesh = new CylinderMesh { TopRadius = 0.8f, BottomRadius = 2.6f, Height = 12.0f, RadialSegments = 4 }, MaterialOverride = redMat });
		towerRoot.AddChild(new MeshInstance3D { Position = new Vector3(0f, 15.5f, 0f), Mesh = new CylinderMesh { TopRadius = 0.35f, BottomRadius = 0.85f, Height = 7.5f, RadialSegments = 4 }, MaterialOverride = whiteMat });
		towerRoot.AddChild(new MeshInstance3D { Position = new Vector3(0f, 20.5f, 0f), Mesh = new CylinderMesh { TopRadius = 0.12f, BottomRadius = 0.32f, Height = 4.2f, RadialSegments = 6 }, MaterialOverride = redMat });
		towerRoot.AddChild(new MeshInstance3D
		{
			Position = new Vector3(0f, 22.8f, 0f),
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Mesh = new SphereMesh { Radius = 0.55f, Height = 1.1f, RadialSegments = 8, Rings = 6 },
			MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(1.0f, 0.22f, 0.16f), EmissionEnabled = true, Emission = new Color(1.0f, 0.20f, 0.12f), EmissionEnergyMultiplier = 3.0f, ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded }
		});
	}

	private static Mesh CreateLowPolyRockMesh()
	{
		var st = new SurfaceTool();
		st.Begin(Mesh.PrimitiveType.Triangles);
		var src = new SphereMesh { Radius = 0.55f, Height = 1.1f, RadialSegments = 7, Rings = 4 };
		var arr = src.GetMeshArrays();
		var verts = (Vector3[])arr[(int)Mesh.ArrayType.Vertex];
		var indices = (int[])arr[(int)Mesh.ArrayType.Index];
		for (int i = 0; i < indices.Length; i++)
		{
			Vector3 v = verts[indices[i]];
			float bump = 0.86f + 0.22f * MathF.Sin(v.X * 6.3f + v.Z * 5.1f) * MathF.Cos(v.Y * 4.7f);
			v.Y = MathF.Max(-0.35f, v.Y * 0.92f);
			st.AddVertex(v * bump);
		}
		st.GenerateNormals();
		return st.Commit();
	}

	private void SpawnStaticPropBatch(string name, Mesh mesh, List<Transform3D> list, Material mat, bool castShadow)
	{
		if (list.Count == 0) return;
		var mm = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = false,
			InstanceCount = list.Count,
			VisibleInstanceCount = list.Count,
			Mesh = mesh
		};
		for (int i = 0; i < list.Count; i++)
			mm.SetInstanceTransform(i, list[i]);
		_staticWorldRoot.AddChild(new MultiMeshInstance3D
		{
			Name = name,
			Multimesh = mm,
			MaterialOverride = mat,
			CastShadow = castShadow ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off
		});
	}

	private void BuildStaticRoadNetwork(CityLayout layout)
	{
		_roadBeautifier.Build(_staticWorldRoot, layout);
	}

	/// <summary>
	/// 与正交 20m 模块化拼路完全同源的路面/人行道顶面高度采样（含北山斜坡线性插值），确保斜坡上人车绝不穿进路面或悬空
	/// </summary>
	public static float SampleRoadEdgeSurfaceY(CityLayout layout, int edgeId, float progress, bool onSidewalk, float worldX, float worldZ)
	{
		float localTerrainY = layout.SampleTerrainHeight(worldX, worldZ);
		if (layout.RoadTiles.Count > 0)
		{
			float tileSurfY = RoadNetworkBeautifier.SampleOrthogonalTileSurfaceY(layout, worldX, worldZ, onSidewalk);
			return MathF.Max(tileSurfY, localTerrainY + 0.04f);
		}
		return localTerrainY + (onSidewalk ? RoadNetworkBeautifier.SidewalkSurfaceOffset : RoadNetworkBeautifier.RoadSurfaceOffset);
	}

	private static readonly float[] _smoothedNpcFootY = new float[4096];
	private static readonly bool[] _smoothedNpcFootInit = new bool[4096];

	/// <summary>
	/// 切换新局时重置 NPC 视觉脚底平滑缓存，避免跨局残留旧高度
	/// </summary>
	public static void ResetNpcFootSmoothing()
	{
		Array.Clear(_smoothedNpcFootInit, 0, _smoothedNpcFootInit.Length);
	}

	/// <summary>
	/// 统一计算任意 NPC 脚底精准贴地/贴路高度（内置轻量视觉平滑阻尼，同时供人群渲染、选中光环、KOL 信标与镜头跟拍共用，彻底杜绝上下跳变闪烁！）
	/// </summary>
	public static float SampleNpcFootY(NPCAgent npc, CityLayout? layout, Core.Simulation.Spatial.NavigationGrid? navGrid)
	{
		if (layout == null) return 0f;

		float targetY;
		if (!npc.InSafeZone && npc.WalkEdgeId >= 0 && npc.WalkEdgeId < layout.Roads.Edges.Count)
		{
			targetY = SampleRoadEdgeSurfaceY(layout, npc.WalkEdgeId, npc.WalkProgress, onSidewalk: true, npc.X, npc.Z);
		}
		else
		{
			float gy = layout.SampleTerrainHeight(npc.X, npc.Z);
			targetY = gy + 0.03f;
			if (navGrid != null)
			{
				byte cost = navGrid.BaseCost[navGrid.ToCellIndex(npc.X, npc.Z)];
				if (cost is Core.Simulation.Spatial.NavigationGrid.CostSidewalk or Core.Simulation.Spatial.NavigationGrid.CostRoadway or Core.Simulation.Spatial.NavigationGrid.CostCrosswalk)
				{
					// 脱边横穿斜坡路口时取周围局部横截面最高点兜底，防止脚陷进路口圆盘下
					float maxAround = gy;
					const float r = 5.5f;
					maxAround = MathF.Max(maxAround, layout.SampleTerrainHeight(npc.X + r, npc.Z));
					maxAround = MathF.Max(maxAround, layout.SampleTerrainHeight(npc.X - r, npc.Z));
					maxAround = MathF.Max(maxAround, layout.SampleTerrainHeight(npc.X, npc.Z + r));
					maxAround = MathF.Max(maxAround, layout.SampleTerrainHeight(npc.X, npc.Z - r));
					targetY = maxAround + (cost == Core.Simulation.Spatial.NavigationGrid.CostSidewalk ? (RoadNetworkBeautifier.SidewalkSurfaceOffset + 0.01f) : (RoadNetworkBeautifier.RoadSurfaceOffset + 0.03f));
				}
			}
		}

		int id = npc.Id;
		if (id >= 0 && id < _smoothedNpcFootY.Length)
		{
			if (!_smoothedNpcFootInit[id] || MathF.Abs(targetY - _smoothedNpcFootY[id]) > 18f)
			{
				_smoothedNpcFootY[id] = targetY;
				_smoothedNpcFootInit[id] = true;
			}
			else
			{
				_smoothedNpcFootY[id] += (targetY - _smoothedNpcFootY[id]) * 0.28f;
			}
			return _smoothedNpcFootY[id];
		}

		return targetY;
	}

	private static Transform3D BuildAlignedSegmentFrame(Vector3 pA, Vector3 pB, Vector3 mid)
	{
		Vector3 dir = (pB - pA).Normalized();
		Vector3 up = Vector3.Up;
		if (MathF.Abs(dir.Dot(up)) > 0.99f) up = Vector3.Right;
		// 标准右手正交基（det = +1）：+X 严格指向行驶方向右侧 right = dir.Cross(up)，-Z 指向前进方向 dir
		Vector3 right = dir.Cross(up).Normalized();
		Vector3 orthoUp = right.Cross(dir).Normalized();
		return new Transform3D(new Basis(right, orthoUp, -dir), mid);
	}

	private void BuildLayoutBuildings(CityLayout layout)
	{
		var buildings = layout.Buildings;
		if (buildings.Count == 0) return;

		// 按类型 + 变体分桶构建 MultiMesh（所有网格已由 GlbMeshExtractor 归零底面至 Y=0，严格贴地）
		var buckets = new Dictionary<(BuildingKind Kind, int VarIdx), List<BuildingFootprint>>();
		var foundations = new List<BuildingFootprint>();

		for (int i = 0; i < buildings.Count; i++)
		{
			var b = buildings[i];
			var meshList = b.Kind switch
			{
				BuildingKind.Skyscraper => SkyscraperMeshes,
				BuildingKind.Commercial => CommercialMeshes,
				_ => SuburbBuildingMeshes
			};

			int varIdx = meshList.Count > 0 ? Math.Abs(b.VariantIndex) % meshList.Count : -1;
			var key = (b.Kind, varIdx);
			if (!buckets.TryGetValue(key, out var list))
			{
				list = new List<BuildingFootprint>(16);
				buckets[key] = list;
			}
			list.Add(b);

			// 郊区与北山民房额外配 1.2m 深水泥/石砌基座，双重杜绝斜坡悬空
			if (b.Kind is BuildingKind.SuburbanHouse or BuildingKind.MountainShelter)
				foundations.Add(b);
		}

		foreach (var kv in buckets)
		{
			var (kind, varIdx) = kv.Key;
			var list = kv.Value;

			var meshList = kind switch
			{
				BuildingKind.Skyscraper => SkyscraperMeshes,
				BuildingKind.Commercial => CommercialMeshes,
				_ => SuburbBuildingMeshes
			};

			if (varIdx >= 0 && varIdx < meshList.Count && meshList[varIdx] != null)
			{
				var mmi = CreatePool(_staticWorldRoot, $"Bld_{kind}_{varIdx}", meshList[varIdx], list.Count, useInstanceColor: false);
				RegisterWeatherTargetPool(mmi);
				var mm = mmi.Multimesh;
				mm.VisibleInstanceCount = list.Count;

				for (int i = 0; i < list.Count; i++)
				{
					var b = list[i];
					var basis = Basis.FromEuler(new Vector3(0f, b.RotationY, 0f)).Scaled(new Vector3(b.Scale, b.Scale, b.Scale));
					mm.SetInstanceTransform(i, new Transform3D(basis, new Vector3(b.CenterX, b.BaseY, b.CenterZ)));
				}
			}
			else
			{
				var mmi = CreatePool(_staticWorldRoot, $"BldFallback_{kind}", new BoxMesh { Size = Vector3.One }, list.Count, useInstanceColor: true);
				RegisterWeatherTargetPool(mmi);
				var mm = mmi.Multimesh;
				mm.VisibleInstanceCount = list.Count;

				for (int i = 0; i < list.Count; i++)
				{
					var b = list[i];
					float h = kind == BuildingKind.Skyscraper ? b.Scale * 2.6f : (kind == BuildingKind.Commercial ? b.Scale * 1.2f : b.Scale * 0.8f);
					var basis = Basis.Identity.Scaled(new Vector3(b.HalfWidth * 2f, h, b.HalfDepth * 2f));
					mm.SetInstanceTransform(i, new Transform3D(basis, new Vector3(b.CenterX, b.BaseY + h * 0.5f, b.CenterZ)));
					mm.SetInstanceColor(i, kind == BuildingKind.Skyscraper ? new Color(0.24f, 0.30f, 0.40f) : new Color(0.38f, 0.35f, 0.32f));
				}
			}
		}

		// 郊区/山地斜坡防悬空地基台座（顶面与 b.BaseY 齐平，向下延伸 1.2m 扎入地形）
		if (foundations.Count > 0)
		{
			const float foundationDepth = 1.2f;
			var fMmi = CreatePool(_staticWorldRoot, "SlopeFoundations", new BoxMesh { Size = Vector3.One }, foundations.Count, useInstanceColor: true);
			var fMm = fMmi.Multimesh;
			fMm.VisibleInstanceCount = foundations.Count;

			for (int i = 0; i < foundations.Count; i++)
			{
				var b = foundations[i];
				var basis = Basis.Identity.Scaled(new Vector3(b.HalfWidth * 2.08f, foundationDepth, b.HalfDepth * 2.08f));
				fMm.SetInstanceTransform(i, new Transform3D(basis, new Vector3(b.CenterX, b.BaseY - foundationDepth * 0.5f + 0.05f, b.CenterZ)));
				fMm.SetInstanceColor(i, new Color(0.36f, 0.37f, 0.39f));
			}
		}
	}

	private void BuildTrees(CityLayout layout)
	{
		var trees = layout.Trees;
		if (trees.Count == 0) return;

		var largeList = new List<TreePlacement>(trees.Count);
		var smallList = new List<TreePlacement>(trees.Count);
		for (int i = 0; i < trees.Count; i++)
		{
			if (trees[i].IsLarge) largeList.Add(trees[i]);
			else smallList.Add(trees[i]);
		}

		SpawnTreeBatch("TreesLarge", largeList, TreeLargeMesh);
		SpawnTreeBatch("TreesSmall", smallList, TreeSmallMesh ?? TreeLargeMesh);
	}

	private void SpawnTreeBatch(string name, List<TreePlacement> list, Mesh? customMesh)
	{
		if (list.Count == 0) return;
		bool isCustom = customMesh != null;
		Mesh mesh = customMesh ?? new CylinderMesh { TopRadius = 0.05f, BottomRadius = 0.16f, Height = 0.75f, RadialSegments = 6 };
		var mmi = CreatePool(_staticWorldRoot, name, mesh, list.Count, useInstanceColor: !isCustom);
		RegisterWeatherTargetPool(mmi);
		var mm = mmi.Multimesh;
		mm.VisibleInstanceCount = list.Count;

		for (int i = 0; i < list.Count; i++)
		{
			var t = list[i];
			var basis = Basis.FromEuler(new Vector3(0f, t.RotationY, 0f)).Scaled(new Vector3(t.Scale, t.Scale, t.Scale));
			float yPos = isCustom ? t.Y : t.Y + t.Scale * 0.375f;
			mm.SetInstanceTransform(i, new Transform3D(basis, new Vector3(t.X, yPos, t.Z)));
			if (!isCustom) mm.SetInstanceColor(i, new Color(0.14f, 0.42f, 0.19f));
		}
	}

	private void BuildLandmarkMarkers(CityLayout layout)
	{
		// 全城 7 大地标统一采用零汉字/零 Emoji 的 C# 程序化 3D 纯图标门头与 96×96 纯图形条件微标（Ubuntu 纯 CPU 零豆腐块）
		BuildArchiveLibraryLandmark(layout);
		BuildAllPureIconSignsAndStoryStations(layout);
	}

	private Sprite3D CreatePureIconBadge(Node3D parent, string name, Vector3 localPos, ImageTexture tex, float pixelSize = 0.085f)
	{
		var sp = new Sprite3D
		{
			Name = name,
			Position = localPos,
			Texture = tex,
			PixelSize = pixelSize,
			Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
			Shaded = false,
			NoDepthTest = true,
			RenderPriority = 10,
			Visible = false
		};
		parent.AddChild(sp);
		return sp;
	}

	private static void AddSignIconPart(Node3D parent, Vector3 pos, Vector3 rotDeg, Mesh mesh, Material mat)
	{
		parent.AddChild(new MeshInstance3D
		{
			Position = pos,
			RotationDegrees = rotDeg,
			Mesh = mesh,
			MaterialOverride = mat,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
		});
	}

	private void BuildAllPureIconSignsAndStoryStations(CityLayout layout)
	{
		// 1. 东区超市（零汉字）：暖黄雨篷 + 3D 立体购物袋图标
		var (sEntryX, sEntryZ, sOutX, sOutZ) = layout.ComputeBuildingSidewalkEntry(layout.SupermarketPoint.X, layout.SupermarketPoint.Z, minClearance: 0.4f);
		float sY = layout.SampleTerrainHeight(sEntryX, sEntryZ);
		var marketSign = new Node3D
		{
			Name = "SupermarketPureIconSign",
			Position = new Vector3(sEntryX, sY, sEntryZ),
			Rotation = new Vector3(0f, MathF.Atan2(sOutX, sOutZ), 0f)
		};
		_staticWorldRoot.AddChild(marketSign);
		var yellowMat = new StandardMaterial3D { AlbedoColor = new Color(0.96f, 0.72f, 0.14f), Roughness = 0.72f };
		var bagBodyMat = new StandardMaterial3D { AlbedoColor = new Color(1.0f, 0.86f, 0.24f), Roughness = 0.60f };
		var bagHandleMat = new StandardMaterial3D { AlbedoColor = new Color(0.98f, 0.96f, 0.90f), Roughness = 0.68f };
		AddSignIconPart(marketSign, new Vector3(0f, 3.8f, 0.35f), Vector3.Zero, new BoxMesh { Size = new Vector3(7.4f, 0.55f, 2.2f) }, yellowMat);
		AddSignIconPart(marketSign, new Vector3(0f, 5.45f, 0.9f), Vector3.Zero, new BoxMesh { Size = new Vector3(1.85f, 1.85f, 0.55f) }, bagBodyMat);
		AddSignIconPart(marketSign, new Vector3(0f, 6.55f, 0.9f), new Vector3(90f, 0f, 0f), new TorusMesh { InnerRadius = 0.42f, OuterRadius = 0.60f, Rings = 14, RingSegments = 6 }, bagHandleMat);
		_storyIconSupermarket = CreatePureIconBadge(marketSign, "SupermarketDepletedIcon", new Vector3(0f, 13.5f, -3.5f), StoryBuildingIcons.CreateSupermarketDepletedIcon());

		// 2. 西区医院（零汉字）：洁白门楣 + 3D 立体红十字
		var (hEntryX, hEntryZ, hOutX, hOutZ) = layout.ComputeBuildingSidewalkEntry(layout.HospitalPoint.X, layout.HospitalPoint.Z, minClearance: 0.4f);
		float hY = layout.SampleTerrainHeight(hEntryX, hEntryZ);
		var hospSign = new Node3D
		{
			Name = "HospitalPureIconSign",
			Position = new Vector3(hEntryX, hY, hEntryZ),
			Rotation = new Vector3(0f, MathF.Atan2(hOutX, hOutZ), 0f)
		};
		_staticWorldRoot.AddChild(hospSign);
		var whiteMat = new StandardMaterial3D { AlbedoColor = new Color(0.94f, 0.96f, 0.98f), Roughness = 0.72f };
		var redMat = new StandardMaterial3D { AlbedoColor = new Color(0.90f, 0.18f, 0.22f), Roughness = 0.55f };
		AddSignIconPart(hospSign, new Vector3(0f, 4.1f, 0.35f), Vector3.Zero, new BoxMesh { Size = new Vector3(7.0f, 0.6f, 2.0f) }, whiteMat);
		AddSignIconPart(hospSign, new Vector3(0f, 5.8f, 1.0f), Vector3.Zero, new BoxMesh { Size = new Vector3(0.65f, 2.1f, 0.28f) }, redMat);
		AddSignIconPart(hospSign, new Vector3(0f, 5.8f, 1.0f), Vector3.Zero, new BoxMesh { Size = new Vector3(2.1f, 0.65f, 0.28f) }, redMat);

		// 3. 图书馆/抗灾资料馆（零汉字）：深蓝/米白 3D 展开书本图标
		float libY = layout.SampleTerrainHeight(layout.LibraryPoint.X, layout.LibraryPoint.Z);
		var libBook = new Node3D { Name = "LibraryOpenBookIcon", Position = new Vector3(layout.LibraryPoint.X, libY + 13.8f, layout.LibraryPoint.Z + 1.2f) };
		_staticWorldRoot.AddChild(libBook);
		var bookSpineMat = new StandardMaterial3D { AlbedoColor = new Color(0.14f, 0.36f, 0.68f), Roughness = 0.65f };
		var bookPageMat = new StandardMaterial3D { AlbedoColor = new Color(0.98f, 0.96f, 0.88f), Roughness = 0.75f };
		AddSignIconPart(libBook, new Vector3(0f, 0f, 0f), Vector3.Zero, new BoxMesh { Size = new Vector3(0.45f, 0.35f, 2.4f) }, bookSpineMat);
		AddSignIconPart(libBook, new Vector3(-1.05f, 0.32f, 0f), new Vector3(0f, 0f, -20f), new BoxMesh { Size = new Vector3(2.1f, 0.22f, 2.3f) }, bookPageMat);
		AddSignIconPart(libBook, new Vector3(1.05f, 0.32f, 0f), new Vector3(0f, 0f, 20f), new BoxMesh { Size = new Vector3(2.1f, 0.22f, 2.3f) }, bookPageMat);

		// 4. 社区药店（零汉字）：浅青雨篷 + 3D 绿十字 + 红白双色胶囊
		var (pEntryX, pEntryZ, pOutX, pOutZ) = layout.ComputeBuildingSidewalkEntry(layout.PharmacyPoint.X, layout.PharmacyPoint.Z, minClearance: 0.4f);
		float pY = layout.SampleTerrainHeight(pEntryX, pEntryZ);
		var pharmSign = new Node3D
		{
			Name = "PharmacyPureIconSign",
			Position = new Vector3(pEntryX, pY, pEntryZ),
			Rotation = new Vector3(0f, MathF.Atan2(pOutX, pOutZ), 0f)
		};
		_staticWorldRoot.AddChild(pharmSign);
		var mintMat = new StandardMaterial3D { AlbedoColor = new Color(0.32f, 0.78f, 0.68f), Roughness = 0.72f };
		var greenCrossMat = new StandardMaterial3D { AlbedoColor = new Color(0.14f, 0.76f, 0.42f), Roughness = 0.56f };
		AddSignIconPart(pharmSign, new Vector3(0f, 3.85f, 0.35f), Vector3.Zero, new BoxMesh { Size = new Vector3(6.8f, 0.55f, 2.0f) }, mintMat);
		AddSignIconPart(pharmSign, new Vector3(-0.9f, 5.55f, 0.9f), Vector3.Zero, new BoxMesh { Size = new Vector3(0.55f, 1.75f, 0.25f) }, greenCrossMat);
		AddSignIconPart(pharmSign, new Vector3(-0.9f, 5.55f, 0.9f), Vector3.Zero, new BoxMesh { Size = new Vector3(1.75f, 0.55f, 0.25f) }, greenCrossMat);
		AddSignIconPart(pharmSign, new Vector3(1.05f, 5.55f, 0.9f), new Vector3(0f, 0f, 45f), new CapsuleMesh { Radius = 0.38f, Height = 1.65f }, redMat);
		AddSignIconPart(pharmSign, new Vector3(1.38f, 5.88f, 0.92f), new Vector3(0f, 0f, 45f), new CylinderMesh { TopRadius = 0.39f, BottomRadius = 0.39f, Height = 0.65f }, whiteMat);
		_storyIconPharmacy = CreatePureIconBadge(pharmSign, "PharmacyDepletedIcon", new Vector3(0f, 13.5f, -3.5f), StoryBuildingIcons.CreatePharmacyDepletedIcon());

		// 5. 五金工坊/车库（零汉字）：橙灰门头 + 3D 交叉扳手与齿轮图标
		var (wEntryX, wEntryZ, wOutX, wOutZ) = layout.ComputeBuildingSidewalkEntry(layout.WorkshopPoint.X, layout.WorkshopPoint.Z, minClearance: 0.4f);
		float wY = layout.SampleTerrainHeight(wEntryX, wEntryZ);
		var workSign = new Node3D
		{
			Name = "WorkshopPureIconSign",
			Position = new Vector3(wEntryX, wY, wEntryZ),
			Rotation = new Vector3(0f, MathF.Atan2(wOutX, wOutZ), 0f)
		};
		_staticWorldRoot.AddChild(workSign);
		var orangeMat = new StandardMaterial3D { AlbedoColor = new Color(0.90f, 0.48f, 0.14f), Roughness = 0.72f };
		var steelMat = new StandardMaterial3D { AlbedoColor = new Color(0.76f, 0.80f, 0.84f), Roughness = 0.42f, Metallic = 0.55f };
		AddSignIconPart(workSign, new Vector3(0f, 3.85f, 0.35f), Vector3.Zero, new BoxMesh { Size = new Vector3(7.0f, 0.55f, 2.0f) }, orangeMat);
		AddSignIconPart(workSign, new Vector3(0f, 5.65f, 0.9f), new Vector3(90f, 0f, 0f), new TorusMesh { InnerRadius = 0.65f, OuterRadius = 1.05f, Rings = 8, RingSegments = 6 }, orangeMat);
		AddSignIconPart(workSign, new Vector3(0f, 5.65f, 1.05f), new Vector3(0f, 0f, 45f), new BoxMesh { Size = new Vector3(0.32f, 2.35f, 0.24f) }, steelMat);
		AddSignIconPart(workSign, new Vector3(0f, 5.65f, 1.05f), new Vector3(0f, 0f, -45f), new BoxMesh { Size = new Vector3(0.32f, 2.35f, 0.24f) }, steelMat);
		_storyIconWorkshop = CreatePureIconBadge(workSign, "WorkshopCraftIcon", new Vector3(0f, 13.5f, -3.5f), StoryBuildingIcons.CreateWorkshopCraftIcon());

		// 6. 变电预警塔（零汉字）：东北红白铁塔旁挂 3D 亮黄闪电徽标（断电切红闪）
		var pwrPos = layout.PowerStationPoint;
		var pwrRoot = new Node3D { Name = "PowerStationPureIcon", Position = new Vector3(pwrPos.X, layout.HelipadBaseY, pwrPos.Z) };
		_staticWorldRoot.AddChild(pwrRoot);
		_powerLightningMat = new StandardMaterial3D
		{
			AlbedoColor = new Color(1.0f, 0.86f, 0.18f),
			Roughness = 0.40f,
			EmissionEnabled = !_cloudCpuLite,
			Emission = new Color(1.0f, 0.78f, 0.12f),
			EmissionEnergyMultiplier = 1.6f
		};
		AddSignIconPart(pwrRoot, new Vector3(0.4f, 13.8f, 2.8f), new Vector3(0f, 0f, -26f), new BoxMesh { Size = new Vector3(0.75f, 2.8f, 0.45f) }, _powerLightningMat);
		AddSignIconPart(pwrRoot, new Vector3(0.0f, 12.1f, 2.8f), new Vector3(0f, 0f, 65f), new BoxMesh { Size = new Vector3(0.65f, 2.1f, 0.45f) }, _powerLightningMat);
		AddSignIconPart(pwrRoot, new Vector3(-0.35f, 10.6f, 2.8f), new Vector3(0f, 0f, -26f), new BoxMesh { Size = new Vector3(0.70f, 2.6f, 0.45f) }, _powerLightningMat);
		_storyIconPower = CreatePureIconBadge(pwrRoot, "PowerOutageIcon", new Vector3(0f, 26.5f, 0f), StoryBuildingIcons.CreatePowerOutageIcon(), pixelSize: 0.11f);

		// 7. 海岸观潮雷达哨（零汉字）：小型白蓝哨亭 + 旋转白色雷达碟盘 + 信号环
		float radX = layout.RadarStationPoint.X;
		float radZ = layout.RadarStationPoint.Z;
		float radY = layout.SampleTerrainHeight(radX, radZ);
		var radRoot = new Node3D { Name = "CoastRadarStation", Position = new Vector3(radX, radY, radZ) };
		_staticWorldRoot.AddChild(radRoot);
		var boothBlueMat = new StandardMaterial3D { AlbedoColor = new Color(0.18f, 0.48f, 0.68f), Roughness = 0.75f };
		AddSignIconPart(radRoot, new Vector3(0f, 2.0f, 0f), Vector3.Zero, new CylinderMesh { TopRadius = 2.6f, BottomRadius = 3.0f, Height = 4.0f, RadialSegments = 8 }, whiteMat);
		AddSignIconPart(radRoot, new Vector3(0f, 4.15f, 0f), Vector3.Zero, new CylinderMesh { TopRadius = 2.8f, BottomRadius = 2.8f, Height = 0.45f, RadialSegments = 8 }, boothBlueMat);
		_radarRingMat = new StandardMaterial3D
		{
			AlbedoColor = new Color(0.24f, 0.88f, 1.0f, 0.35f),
			Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
		};
		AddSignIconPart(radRoot, new Vector3(0f, 0.25f, 0f), Vector3.Zero, new TorusMesh { InnerRadius = 3.6f, OuterRadius = 4.1f, Rings = 20, RingSegments = 6 }, _radarRingMat);

		_radarDishPivot = new Node3D { Name = "RadarDishPivot", Position = new Vector3(0f, 5.2f, 0f) };
		radRoot.AddChild(_radarDishPivot);
		AddSignIconPart(_radarDishPivot, new Vector3(0f, 0f, 0f), Vector3.Zero, new CylinderMesh { TopRadius = 0.35f, BottomRadius = 0.48f, Height = 1.6f, RadialSegments = 6 }, boothBlueMat);
		AddSignIconPart(_radarDishPivot, new Vector3(0f, 1.0f, 0.55f), new Vector3(65f, 0f, 0f), new CylinderMesh { TopRadius = 2.2f, BottomRadius = 0.65f, Height = 0.9f, RadialSegments = 12 }, whiteMat);
		AddSignIconPart(_radarDishPivot, new Vector3(0f, 1.5f, 1.6f), new Vector3(65f, 0f, 0f), new SphereMesh { Radius = 0.28f, Height = 0.56f, RadialSegments = 8, Rings = 6 }, redMat);
		_storyIconRadar = CreatePureIconBadge(radRoot, "RadarLockedIcon", new Vector3(0f, 11.2f, 0f), StoryBuildingIcons.CreateRadarLockedIcon());
	}

	/// <summary>
	/// 透传方案 B 剧情建筑高光 VFX（电弧 / 焊花冲击环），不暴露内部管理器实例
	/// </summary>
	public void SpawnStoryVfx(DisasterVfxType type, float worldX, float worldZ, float groundY, float radius) =>
		_vfxManager.SpawnVisualEvent(type, worldX, worldZ, groundY, radius);

	/// <summary>
	/// 切换变电预警塔断电视觉（仅熄灭暖光 OmniLight3D + 红闪闪电，强制保留 >= 50% 环境底光，绝不黑屏！）
	/// </summary>
	public void SetPowerOutageVisual(bool isOutage)
	{
		if (_powerOutageActive == isOutage) return;
		_powerOutageActive = isOutage;
		_powerOutageElapsedSec = 0f;
		if (!isOutage)
		{
			for (int i = 0; i < _warmMicroLights.Count && i < _warmMicroLightBaseEnergies.Count; i++)
				if (GodotObject.IsInstanceValid(_warmMicroLights[i]))
					_warmMicroLights[i].LightEnergy = _warmMicroLightBaseEnergies[i];
		}
	}

	/// <summary>
	/// 同步方案 B 全部剧情建筑的动态 3D 表现与条件式纯图形微标（严格控制全城同屏可见 <= 3 个！）
	/// </summary>
	public void SyncStoryBuildingsVisual(SimulationEngine engine, float deltaSec)
	{
		_storyAnimClockSec += deltaSec;
		var sb = engine.StoryBuildings;
		SetPowerOutageVisual(!sb.PowerOnline);

		if (_powerOutageActive)
		{
			_powerOutageElapsedSec += deltaSec;
			bool flickerOn = _powerOutageElapsedSec < 1.1f && ((int)(_powerOutageElapsedSec * 14f) % 2 == 0);
			for (int i = 0; i < _warmMicroLights.Count && i < _warmMicroLightBaseEnergies.Count; i++)
				if (GodotObject.IsInstanceValid(_warmMicroLights[i]))
					_warmMicroLights[i].LightEnergy = flickerOn ? _warmMicroLightBaseEnergies[i] * 0.7f : 0f;
		}

		if (_powerLightningMat != null && GodotObject.IsInstanceValid(_powerLightningMat))
		{
			bool redFlash = _powerOutageActive && ((int)(_storyAnimClockSec * 4.5f) % 2 == 0);
			_powerLightningMat.AlbedoColor = _powerOutageActive
				? (redFlash ? new Color(1.0f, 0.20f, 0.18f) : new Color(0.55f, 0.12f, 0.12f))
				: new Color(1.0f, 0.86f, 0.18f);
			if (!_cloudCpuLite)
			{
				_powerLightningMat.EmissionEnabled = true;
				_powerLightningMat.Emission = _powerLightningMat.AlbedoColor;
				_powerLightningMat.EmissionEnergyMultiplier = _powerOutageActive ? (redFlash ? 2.6f : 0.4f) : 1.4f;
			}
		}

		if (_radarDishPivot != null && GodotObject.IsInstanceValid(_radarDishPivot))
		{
			float rotSpeed = sb.RadarOmenLocked ? 2.6f : (sb.PowerOnline ? 0.65f : 0.08f);
			_radarDishPivot.RotateY(rotSpeed * deltaSec);
		}
		if (_radarRingMat != null && GodotObject.IsInstanceValid(_radarRingMat))
		{
			float pulse = sb.RadarOmenLocked ? (0.45f + 0.45f * MathF.Abs(MathF.Sin(_storyAnimClockSec * 3.8f))) : 0.28f;
			_radarRingMat.AlbedoColor = sb.RadarOmenLocked
				? new Color(0.18f, 0.96f, 1.0f, pulse)
				: (sb.PowerOnline ? new Color(0.24f, 0.88f, 1.0f, 0.28f) : new Color(0.55f, 0.55f, 0.58f, 0.20f));
		}

		// 条件式 96×96 纯图形微标按优先级最多同屏显示 3 个（正常运营全隐藏，保持画面极简清爽）
		int shown = 0;
		void ApplyBadge(Sprite3D? sp, bool want)
		{
			if (sp == null || !GodotObject.IsInstanceValid(sp)) return;
			bool show = want && shown < 3;
			sp.Visible = show;
			if (show) shown++;
		}
		ApplyBadge(_storyIconPower, !sb.PowerOnline);
		ApplyBadge(_storyIconWorkshop, sb.WorkshopCraftPulseSec > 0.05f);
		ApplyBadge(_storyIconRadar, sb.RadarOmenLocked && sb.RadarPulseSec > 0.05f);
		ApplyBadge(_storyIconPharmacy, sb.PharmacyDepleted);
		ApplyBadge(_storyIconSupermarket, engine.SupermarketStockDays <= 0.01f && engine.SupermarketInitialStockDays > 0f);
	}

	private void BuildArchiveLibraryLandmark(CityLayout layout)
	{
		float lx = layout.LibraryPoint.X;
		float lz = layout.LibraryPoint.Z;
		float gy = layout.SampleTerrainHeight(lx, lz);

		var libRoot = new Node3D
		{
			Name = "ArchiveLibraryLandmark",
			Position = new Vector3(lx, gy, lz)
		};
		_staticWorldRoot.AddChild(libRoot);

		var marbleMat = new StandardMaterial3D { AlbedoColor = new Color(0.88f, 0.87f, 0.82f), Roughness = 0.78f };
		var roofBlueMat = new StandardMaterial3D { AlbedoColor = new Color(0.14f, 0.34f, 0.62f), Roughness = 0.55f };
		var goldTrimMat = new StandardMaterial3D { AlbedoColor = new Color(0.95f, 0.76f, 0.28f), Roughness = 0.35f, Metallic = 0.45f };

		// 1. 圆形花岗岩广场石阶底座
		libRoot.AddChild(new MeshInstance3D
		{
			Name = "PlazaBase",
			Position = new Vector3(0f, 0.35f, 0f),
			Mesh = new CylinderMesh { TopRadius = 10.2f, BottomRadius = 11.2f, Height = 0.7f, RadialSegments = 16 },
			MaterialOverride = marbleMat
		});

		// 2. 资料馆主大厅建筑本体
		libRoot.AddChild(new MeshInstance3D
		{
			Name = "LibraryHall",
			Position = new Vector3(0f, 4.4f, 0f),
			Mesh = new BoxMesh { Size = new Vector3(11.6f, 7.6f, 9.6f) },
			MaterialOverride = marbleMat
		});

		// 3. 屋檐金边与古典穹顶
		libRoot.AddChild(new MeshInstance3D
		{
			Name = "GoldCornice",
			Position = new Vector3(0f, 8.4f, 0f),
			Mesh = new BoxMesh { Size = new Vector3(12.6f, 0.65f, 10.6f) },
			MaterialOverride = goldTrimMat
		});
		libRoot.AddChild(new MeshInstance3D
		{
			Name = "LibraryDome",
			Position = new Vector3(0f, 9.2f, 0f),
			Mesh = new SphereMesh { Radius = 4.6f, Height = 5.4f, RadialSegments = 16, Rings = 8 },
			MaterialOverride = roofBlueMat
		});

		// 4. 正面四根古典立柱
		float[] colX = { -4.4f, -1.6f, 1.6f, 4.4f };
		for (int i = 0; i < colX.Length; i++)
		{
			libRoot.AddChild(new MeshInstance3D
			{
				Name = $"Pillar_{i}",
				Position = new Vector3(colX[i], 4.4f, 5.15f),
				Mesh = new CylinderMesh { TopRadius = 0.42f, BottomRadius = 0.48f, Height = 7.6f, RadialSegments = 10 },
				MaterialOverride = marbleMat
			});
		}

		// 5. 地面柔和青金色知识光环（清晰标示 AI 入馆研读范围，关闭阴影防止穿帮黑影）
		libRoot.AddChild(new MeshInstance3D
		{
			Name = "LibraryAuraRing",
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Position = new Vector3(0f, 0.16f, 0f),
			Mesh = new TorusMesh { InnerRadius = 11.6f, OuterRadius = 12.0f, Rings = 28, RingSegments = 6 },
			MaterialOverride = new StandardMaterial3D
			{
				AlbedoColor = new Color(0.32f, 0.85f, 1.0f, 0.30f),
				Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
			}
		});
	}

	/// <summary>
	/// 在地图四周外部（可活动边界外缘 ±1.07 × HalfSize）标注醒目的 3D「东 / 南 / 西 / 北」方位指示牌，
	/// 始终朝向镜头清晰可读（北=-Z / 南=+Z / 东=+X / 西=-X），方便高空俯瞰与旋转视角时快速辨识空间方位。
	/// </summary>
	private void BuildCompassBoundaryMarkers(CityLayout layout)
	{
		var compassRoot = new Node3D { Name = "CompassBoundaryMarkers" };
		_staticWorldRoot.AddChild(compassRoot);

		var labelFont = new SystemFont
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

		float edgeDist = layout.HalfSize * 1.07f;
		var dirs = new (string Id, string MainText, string SubText, float X, float Z, float ArrowYaw, Color Accent)[]
		{
			("North", "北  N", "北山安全区", 0f, -edgeDist, 0f, new Color(0.45f, 0.92f, 1.0f)),
			("South", "南  S", "南城入口",   0f,  edgeDist, MathF.PI, new Color(0.98f, 0.84f, 0.45f)),
			("East",  "东  E", "超市 · 停机坪", edgeDist, 0f, -MathF.PI * 0.5f, new Color(0.68f, 0.96f, 0.62f)),
			("West",  "西  W", "医院 · 西郊", -edgeDist, 0f, MathF.PI * 0.5f, new Color(0.84f, 0.78f, 1.0f))
		};

		foreach (var d in dirs)
		{
			float gy = layout.SampleTerrainHeight(d.X, d.Z);
			float liftY = d.Id == "North" ? MathF.Max(gy + 12f, 26f) : gy + 15f;

			var anchor = new Node3D
			{
				Name = $"Compass_{d.Id}",
				Position = new Vector3(d.X, 0f, d.Z)
			};
			compassRoot.AddChild(anchor);

			// 1. 地面轻量化指向三角锥坐标标（无阴影，标明外缘方位锚点）
			var arrowMesh = new PrismMesh { Size = new Vector3(8.5f, 1.2f, 12.0f) };
			var arrowNode = new MeshInstance3D
			{
				Name = "DirectionChevron",
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				Position = new Vector3(0f, gy + 0.75f, 0f),
				Rotation = new Vector3(-MathF.PI * 0.5f, d.ArrowYaw, 0f),
				Mesh = arrowMesh,
				MaterialOverride = new StandardMaterial3D
				{
					AlbedoColor = new Color(d.Accent.R, d.Accent.G, d.Accent.B, 0.62f),
					Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
					ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
				}
			};
			anchor.AddChild(arrowNode);

			// 2. 主方位大字（北 N / 南 S / 东 E / 西 W）：Billboard 始终面向镜头、黑边描边确保亮雪/绿草/夜灾背景均高对比可读
			var lblMain = new Label3D
			{
				Name = "MainLabel",
				Text = d.MainText,
				Font = labelFont,
				FontSize = 144,
				OutlineSize = 26,
				PixelSize = 0.135f,
				Modulate = d.Accent,
				OutlineModulate = new Color(0.05f, 0.08f, 0.14f, 0.94f),
				Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
				Shaded = false,
				DoubleSided = true,
				Position = new Vector3(0f, liftY + 6.5f, 0f)
			};
			anchor.AddChild(lblMain);

			// 3. 方向地标副标（浅白蓝小字，强化城市空间方位对照）
			var lblSub = new Label3D
			{
				Name = "SubLabel",
				Text = d.SubText,
				Font = labelFont,
				FontSize = 68,
				OutlineSize = 14,
				PixelSize = 0.105f,
				Modulate = new Color(0.92f, 0.96f, 1.0f, 0.88f),
				OutlineModulate = new Color(0.05f, 0.08f, 0.14f, 0.90f),
				Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
				Shaded = false,
				DoubleSided = true,
				Position = new Vector3(0f, liftY - 5.5f, 0f)
			};
			anchor.AddChild(lblSub);
		}
	}

	private void AddGroundLandmarkRing(string name, float x, float z, float y, Color color)
	{
		var ring = new MeshInstance3D
		{
			Name = name,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Position = new Vector3(x, y, z),
			Mesh = new TorusMesh { InnerRadius = 5.4f, OuterRadius = 6.0f, Rings = 24, RingSegments = 6 },
			MaterialOverride = new StandardMaterial3D
			{
				AlbedoColor = color,
				Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
			}
		};
		_staticWorldRoot.AddChild(ring);
	}

	public void ResetVisualInterpolation()
	{
		Array.Clear(_prevVehInit, 0, _prevVehInit.Length);
		Array.Clear(_prevNpcInit, 0, _prevNpcInit.Length);
	}

	/// <summary>
	/// 在每次 _engine.Step(fixedStep) 前记录车辆与市民上一物理步位置与朝向，供高刷渲染帧线性插值消除 20Hz 抖动
	/// </summary>
	public void CapturePrevVisualSnapshot(SimulationEngine engine)
	{
		var vehicles = engine.Vehicles;
		for (int i = 0; i < vehicles.Count; i++)
		{
			var v = vehicles[i];
			if ((uint)v.Id >= MaxInterpVehicles) continue;
			_prevVehX[v.Id] = v.X;
			_prevVehZ[v.Id] = v.Z;
			_prevVehHx[v.Id] = v.HeadingX;
			_prevVehHz[v.Id] = v.HeadingZ;
			_prevVehInit[v.Id] = true;
		}

		var agents = engine.Agents;
		for (int i = 0; i < agents.Count; i++)
		{
			var a = agents[i];
			if ((uint)a.Id >= MaxInterpAgents) continue;
			_prevNpcX[a.Id] = a.X;
			_prevNpcZ[a.Id] = a.Z;
			_prevNpcInit[a.Id] = true;
		}
	}

	/// <summary>
	/// 计算单个 NPC 与其搭乘车辆完全同源同帧的插值坐标（确保车体、光环、名牌与镜头 4 者零相对滑移）
	/// </summary>
	public (float X, float Z, float Y, bool IsInVehicle) SampleInterpolatedFocusTarget(
		SimulationEngine engine,
		int npcId,
		float renderAlpha)
	{
		var a = engine.Agents[npcId];
		float alpha = Math.Clamp(renderAlpha, 0f, 1f);

		if (a.IsAlive && a.VehicleId is int vid && vid >= 0 && vid < engine.Vehicles.Count)
		{
			var v = engine.Vehicles[vid];
			SampleInterpolatedVehiclePose(v, alpha, out float vx, out float vz, out _, out _);
			float roadY = SampleRoadEdgeSurfaceY(engine.Layout, v.CurrentEdgeId, v.EdgeProgress, onSidewalk: false, vx, vz);
			return (vx, vz, roadY, true);
		}

		float nx = a.X;
		float nz = a.Z;
		if ((uint)a.Id < MaxInterpAgents && _prevNpcInit[a.Id])
		{
			float dx = a.X - _prevNpcX[a.Id];
			float dz = a.Z - _prevNpcZ[a.Id];
			if (dx * dx + dz * dz < 144f) // 瞬移 > 12m 时不插值防止跨图拉丝
			{
				nx = _prevNpcX[a.Id] + dx * alpha;
				nz = _prevNpcZ[a.Id] + dz * alpha;
			}
		}
		float fy = SampleNpcFootY(a, engine.Layout, engine.NavGrid);
		return (nx, nz, fy, false);
	}

	private void SampleInterpolatedVehiclePose(
		VehicleAgent v,
		float alpha,
		out float outX,
		out float outZ,
		out float outHx,
		out float outHz)
	{
		outX = v.X;
		outZ = v.Z;
		outHx = v.HeadingX;
		outHz = v.HeadingZ;

		if ((uint)v.Id >= MaxInterpVehicles || !_prevVehInit[v.Id]) return;

		float dx = v.X - _prevVehX[v.Id];
		float dz = v.Z - _prevVehZ[v.Id];
		if (dx * dx + dz * dz > 225f) return; // 瞬移/重置 > 15m 不插值

		outX = _prevVehX[v.Id] + dx * alpha;
		outZ = _prevVehZ[v.Id] + dz * alpha;

		float hx = _prevVehHx[v.Id] + (v.HeadingX - _prevVehHx[v.Id]) * alpha;
		float hz = _prevVehHz[v.Id] + (v.HeadingZ - _prevVehHz[v.Id]) * alpha;
		float len2 = hx * hx + hz * hz;
		if (len2 > 0.0001f)
		{
			float inv = 1f / MathF.Sqrt(len2);
			outHx = hx * inv;
			outHz = hz * inv;
		}
	}

	public void BindSceneAtmosphere(WorldEnvironment? worldEnv, DirectionalLight3D? sunLight, GodCameraController? camera, bool cloudCpuLite = false)
	{
		_cloudCpuLite = cloudCpuLite;
		if (_waterSurfaceMat != null) _waterSurfaceMat.SetShaderParameter("u_lite_opaque", cloudCpuLite ? 1.0f : 0.0f);
		if (_waterSideMat != null) _waterSideMat.SetShaderParameter("u_lite_opaque", cloudCpuLite ? 1.0f : 0.0f);
		if (_waterSurfaceNode != null)
			_waterSurfaceNode.MaterialOverride = cloudCpuLite ? (Material?)_waterSurfaceLiteMat : _waterSurfaceMat;
		if (_waterSlicesNode != null)
			_waterSlicesNode.MaterialOverride = cloudCpuLite ? (Material?)_waterSideLiteMat : _waterSideMat;
		if (_studioFloorNode != null)
			_studioFloorNode.MaterialOverride = (!cloudCpuLite && _studioFloorShaderMat != null)
				? (Material)_studioFloorShaderMat
				: _studioFloorFallbackMat;

		_vfxManager?.BindSceneAtmosphere(worldEnv, sunLight, camera, cloudCpuLite, (studioColor, severity) =>
		{
			_curDisasterSeverity = severity;
			_studioFloorShaderMat?.SetShaderParameter("u_studio_color", studioColor);
			if (_studioFloorFallbackMat != null)
				_studioFloorFallbackMat.AlbedoColor = studioColor;
		});
	}

	public void SyncDynamicWorld(SimulationEngine engine, int selectedNpcId, float deltaSec, bool revealSaboteurs = false, float renderAlpha = 1f, bool showFocusNpcBadge = true)
	{
		_clock += deltaSec;
		float alpha = Math.Clamp(renderAlpha, 0f, 1f);
		SyncRoadHeatmap(engine.Layout);
		SyncVehicles(engine.Vehicles, engine.Layout, alpha);
		SyncKolMarkers(engine, alpha);
		SyncBuiltShelters(engine);
		SyncCivilizationRelics(engine);
		SyncEvacuationHelipad(engine, deltaSec);
		SyncSaboteurRevealMarkers(engine, revealSaboteurs, alpha);
		SyncDiegeticBadges(engine, selectedNpcId, alpha, showFocusNpcBadge);
		SyncWaterLevelForDisaster(engine, deltaSec);
		_vfxManager.Sync(engine, deltaSec);
		SyncStoryBuildingsVisual(engine, deltaSec);

		if (selectedNpcId >= 0 && selectedNpcId < engine.Agents.Count)
		{
			var sel = engine.Agents[selectedNpcId];
			// 已登机或已乘机脱离的乘客隐藏地面选中光环；已进入地堡内部时将光环扩大贴合地堡外圈，清晰标示其所在地堡
			if (sel.IsBoardedEvacAircraft || sel.HasEscapedRegion)
			{
				_selectionRing.Visible = false;
			}
			else if (sel.ShelteredInId is int selShId && selShId >= 0 && selShId < engine.BuiltShelters.Count && engine.BuiltShelters[selShId].IsOperational)
			{
				var sh = engine.BuiltShelters[selShId];
				float gy = engine.Layout.SampleTerrainHeight(sh.X, sh.Z);
				float pulse = 3.8f + Mathf.Sin(_clock * 5f) * 0.25f;
				_selectionRing.Visible = true;
				_selectionRing.Position = new Vector3(sh.X, gy + 0.26f, sh.Z);
				_selectionRing.Scale = new Vector3(pulse, 1f, pulse);
			}
			else
			{
				var (ix, iz, iy, inVeh) = SampleInterpolatedFocusTarget(engine, selectedNpcId, alpha);
				float baseScale = inVeh ? 2.15f : 1.0f;
				float pulse = baseScale * (1.0f + Mathf.Sin(_clock * 6f) * (inVeh ? 0.06f : 0.12f));
				_selectionRing.Visible = true;
				_selectionRing.Position = new Vector3(ix, iy + 0.16f, iz);
				_selectionRing.Scale = new Vector3(pulse, 1f, pulse);
			}
		}
		else
		{
			_selectionRing.Visible = false;
		}
	}

	/// <summary>
	/// 海啸 / 洪水 / 倒灌爆发时实时抬升东南树脂海湾水位漫过沙滩；
	/// 极寒暴雪局随临近灾爆平滑切换为冻冰/冷青质感（--cloud-cpu-lite 自动同步纯色不透明材质与高度）。
	/// </summary>
	private void SyncWaterLevelForDisaster(SimulationEngine engine, float deltaSec)
	{
		bool isFlood = false;
		bool isBlizzard = _activeBiomeTheme.Kind == BiomeThemeKind.BlizzardSnow;
		for (int i = 0; i < engine.Disasters.Count; i++)
		{
			string nm = engine.Disasters[i].Name;
			if (nm.Contains("海啸", StringComparison.Ordinal) || nm.Contains("倒灌", StringComparison.Ordinal)
				|| nm.Contains("洪水", StringComparison.Ordinal) || nm.Contains("潮", StringComparison.Ordinal)
				|| nm.Contains("淹", StringComparison.Ordinal))
			{
				isFlood = true;
			}
			if (nm.Contains("暴雪", StringComparison.Ordinal) || nm.Contains("极寒", StringComparison.Ordinal)
				|| nm.Contains("冰封", StringComparison.Ordinal) || nm.Contains("寒潮", StringComparison.Ordinal))
			{
				isBlizzard = true;
			}
		}

		float targetWater = 0f;
		if (engine.RemainingCountdownHours <= 0f)
			targetWater = isFlood ? (2.2f + MathF.Sin(_clock * 0.8f) * 0.45f) : (MathF.Sin(_clock * 0.6f) * 0.14f);

		float targetIce = isBlizzard ? Math.Clamp(_curDisasterSeverity, 0f, 1f) : 0f;

		// 联动全灾种统一登场与满破拦截演出：海啸先退潮 1.0s 再猛涨、极寒 3s 速冻海湾与覆雪、磁暴暖光频闪骤灭、疫病影棚转枯绿
		var onset = engine.OnsetDirector;
		var onsetPlan = onset.ActivePlan;
		if (onsetPlan != null)
		{
			if (onsetPlan.Family == DisasterOnsetFamily.TsunamiFlood)
			{
				if (onsetPlan.IsMitigated)
					targetWater = 0f;
				else if (onset.ElapsedSec < 1.0f)
					targetWater = -2.8f; // 先退潮露底 1.0s
				else
					targetWater = 3.8f;  // 猛抬巨浪冲岸
			}
			else if (onsetPlan.Family == DisasterOnsetFamily.BlizzardFreeze)
			{
				targetIce = onsetPlan.IsMitigated ? 0f : Math.Clamp(onset.ElapsedSec / 3.0f, 0f, 1f);
				_weatherOverlayMat?.SetShaderParameter("u_cover_amount", Math.Clamp(targetIce * 0.95f, 0f, 0.95f));
				_terrainShaderMat?.SetShaderParameter("u_cover_amount", Math.Clamp(targetIce * 0.95f, 0f, 0.95f));
			}
			else if (onsetPlan.Family == DisasterOnsetFamily.StormEmpAlien && !onsetPlan.IsMitigated)
			{
				// 城镇暖光 OmniLight3D 频闪骤灭
				bool flickerOn = onset.ElapsedSec < 1.2f && ((int)(onset.ElapsedSec * 14f) % 2 == 0);
				for (int li = 0; li < _warmMicroLights.Count; li++)
					if (GodotObject.IsInstanceValid(_warmMicroLights[li]))
						_warmMicroLights[li].LightEnergy = flickerOn ? 1.6f : 0.0f;
			}
			else if (onsetPlan.Family == DisasterOnsetFamily.PlagueToxicSpore && !onsetPlan.IsMitigated)
			{
				Color sickGreen = new(0.32f, 0.40f, 0.24f);
				_studioFloorShaderMat?.SetShaderParameter("u_studio_color", sickGreen);
				if (_studioFloorFallbackMat != null) _studioFloorFallbackMat.AlbedoColor = sickGreen;
			}
		}

		float lerpK = Math.Clamp(deltaSec * (onsetPlan != null ? 3.4f : 1.2f), 0.01f, 1f);
		_curWaterLevel = Mathf.Lerp(_curWaterLevel, targetWater, lerpK);
		_curIceAmount = Mathf.Lerp(_curIceAmount, targetIce, lerpK);

		if (_cloudCpuLite)
		{
			// 轻量模式直接移动不透明水面高度与切换冰面纯色，零深度拷贝开销
			if (_waterSurfaceNode != null)
				_waterSurfaceNode.Position = new Vector3(0f, _curWaterLevel, 0f);
			if (_waterSurfaceLiteMat != null)
				_waterSurfaceLiteMat.AlbedoColor = new Color(0.20f, 0.56f, 0.54f).Lerp(new Color(0.72f, 0.87f, 0.95f), _curIceAmount);
			if (_waterSideLiteMat != null)
				_waterSideLiteMat.AlbedoColor = new Color(0.12f, 0.36f, 0.38f).Lerp(new Color(0.46f, 0.68f, 0.82f), _curIceAmount);
		}
		else
		{
			_waterSurfaceMat?.SetShaderParameter("u_water_level", _curWaterLevel);
			_waterSideMat?.SetShaderParameter("u_water_level", _curWaterLevel);
			_waterSurfaceMat?.SetShaderParameter("u_ice_amount", _curIceAmount);
			_waterSideMat?.SetShaderParameter("u_ice_amount", _curIceAmount);
		}
	}

	/// <summary>
	/// 已取消地面暗红圆圈与头顶红棱锥，内奸透视/天眼身份统一由右侧 NPC 头像右上角「笑面虎面具」徽章呈现。
	/// </summary>
	private void SyncSaboteurRevealMarkers(SimulationEngine engine, bool revealSaboteurs, float renderAlpha)
	{
		for (int i = 0; i < MaxSaboteurRevealSlots; i++)
		{
			_saboteurRevealRings[i].Visible = false;
			_saboteurRevealBeacons[i].Visible = false;
		}
	}

	/// <summary>
	/// 更新长焦防雾洗白 3D Diegetic 浮牌（纯净观演模式下自动隐藏焦点人物大横幅名牌保持画面整洁）
	/// </summary>
	private void SyncDiegeticBadges(SimulationEngine engine, int selectedNpcId, float renderAlpha, bool showFocusNpcBadge = true)
	{
		// 1. 停机坪常驻浮牌（始终锐利可读）
		if (_helipadBadge != null)
		{
			var pad = engine.Helipad;
			string badgeText = pad.State switch
			{
				EvacAircraftState.Departed => $"机坪 已起飞({pad.DepartedNpcIds.Count}人)",
				EvacAircraftState.Destroyed => "机坪 已损毁",
				EvacAircraftState.WarmingUp => $"机坪 {pad.BoardedNpcIds.Count}/{pad.Capacity} · 预热中",
				_ => $"机坪 {pad.BoardedNpcIds.Count}/{pad.Capacity} · 油{pad.FuelPercent:F0}%"
			};
			Color padBorder = pad.State switch
			{
				EvacAircraftState.Destroyed => new Color(1.0f, 0.34f, 0.30f),
				EvacAircraftState.WarmingUp => new Color(0.28f, 0.92f, 1.0f),
				EvacAircraftState.ReadyBoarding => new Color(0.32f, 0.96f, 0.62f),
				_ => new Color(1.0f, 0.78f, 0.28f)
			};
			_helipadBadge.Update(
				visible: true,
				worldPos: new Vector3(pad.X, pad.BaseY + 13.5f, pad.Z),
				text: badgeText,
				accentColor: padBorder);
		}

		// 2. 超市浮牌（仅余粮 < 35% 或已搬空时浮出告警，避免满屏标签）
		if (_supermarketBadge != null)
		{
			float ratio = engine.SupermarketInitialStockDays > 0.01f
				? engine.SupermarketStockDays / engine.SupermarketInitialStockDays
				: 0f;
			bool showMarket = ratio < 0.35f;
			if (showMarket)
			{
				float gy = engine.Layout.SampleTerrainHeight(engine.Layout.SupermarketPoint.X, engine.Layout.SupermarketPoint.Z);
				string mText = ratio <= 0.01f ? "超市 · 已搬空" : $"超市 · 余粮{ratio * 100f:F0}%";
				_supermarketBadge.Update(true, new Vector3(engine.Layout.SupermarketPoint.X, gy + 11.5f, engine.Layout.SupermarketPoint.Z), mText, new Color(1.0f, 0.48f, 0.24f));
			}
			else
			{
				_supermarketBadge.Hide();
			}
		}

		// 3. 主防空洞浮牌（仅标记当前入住人数最多的完好掩体）
		if (_shelterBadge != null)
		{
			BuiltShelter? topSh = null;
			for (int i = 0; i < engine.BuiltShelters.Count; i++)
			{
				var sh = engine.BuiltShelters[i];
				if (!sh.IsOperational) continue;
				if (topSh == null || sh.OccupantCount > topSh.OccupantCount)
					topSh = sh;
			}
			if (topSh != null && topSh.OccupantCount > 0)
			{
				float gy = engine.Layout.SampleTerrainHeight(topSh.X, topSh.Z);
				_shelterBadge.Update(true, new Vector3(topSh.X, gy + 9.2f, topSh.Z), $"防空洞 · {topSh.OccupantCount}/{topSh.Capacity}人", new Color(0.32f, 0.94f, 0.66f));
			}
			else
			{
				_shelterBadge.Hide();
			}
		}

		// 4. 当前焦点人物名牌（纯净观演模式传 showFocusNpcBadge=false，隐藏挡人的大横幅名牌，由右侧头像高亮承接）
		if (_focusNpcBadge != null)
		{
			if (showFocusNpcBadge && selectedNpcId >= 0 && selectedNpcId < engine.Agents.Count)
			{
				var a = engine.Agents[selectedNpcId];
				if (a.IsAlive && !a.HasEscapedRegion && !a.IsBoardedEvacAircraft)
				{
					var (ix, iz, fy, inVeh) = SampleInterpolatedFocusTarget(engine, selectedNpcId, renderAlpha);
					float ox = inVeh ? 0f : a.VisualOffsetX;
					float oz = inVeh ? 0f : a.VisualOffsetZ;
					string tag = a.IsKol ? $"★{a.Name} · {a.Occupation}" : $"{a.Name} · {a.Occupation}";
					Color border = a.IsKol ? new Color(1.0f, 0.80f, 0.26f) : new Color(0.24f, 0.88f, 1.0f);
					_focusNpcBadge.Update(true, new Vector3(ix + ox, fy + (inVeh ? 9.8f : 8.6f), iz + oz), tag, border);
				}
				else
				{
					_focusNpcBadge.Hide();
				}
			}
			else
			{
				_focusNpcBadge.Hide();
			}
		}
	}

	/// <summary>
	/// 轻量 3D 防雾洗白浮牌（SubViewport 按需 Once 刷新，使用 fog_disabled 着色器确保 100m~338m 清晰锐利）
	/// </summary>
	private sealed class DiegeticWorldBadge
	{
		private readonly MeshInstance3D _quad;
		private readonly SubViewport _viewport;
		private readonly PanelContainer _panel;
		private readonly StyleBoxFlat _style;
		private readonly Label _label;
		private string _lastText = string.Empty;
		private Color _lastAccent;

		public DiegeticWorldBadge(Node3D parent, string name, Shader? shader, Font? font, float widthMeters, float heightMeters, Color initialAccent)
		{
			_viewport = new SubViewport
			{
				Name = $"{name}_VP",
				Size = new Vector2I(320, 74),
				TransparentBg = true,
				Disable3D = true,
				RenderTargetUpdateMode = SubViewport.UpdateMode.Once
			};
			parent.AddChild(_viewport);

			_style = new StyleBoxFlat
			{
				BgColor = new Color(0.05f, 0.08f, 0.14f, 0.88f),
				BorderColor = initialAccent,
				BorderWidthLeft = 3, BorderWidthRight = 3, BorderWidthTop = 3, BorderWidthBottom = 3,
				CornerRadiusTopLeft = 14, CornerRadiusTopRight = 14, CornerRadiusBottomLeft = 14, CornerRadiusBottomRight = 14,
				ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 6, ContentMarginBottom = 6
			};
			_panel = new PanelContainer
			{
				AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f
			};
			_panel.AddThemeStyleboxOverride("panel", _style);
			_viewport.AddChild(_panel);

			_label = new Label
			{
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center,
				SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
				SizeFlagsVertical = Control.SizeFlags.ExpandFill
			};
			if (font != null)
				_label.AddThemeFontOverride("font", font);
			_label.AddThemeFontSizeOverride("font_size", 26);
			_label.AddThemeColorOverride("font_color", new Color(0.97f, 0.98f, 1.0f));
			_label.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.04f, 0.08f, 0.95f));
			_label.AddThemeConstantOverride("outline_size", 4);
			_panel.AddChild(_label);

			Material mat;
			if (shader != null)
			{
				var sm = new ShaderMaterial { Shader = shader, RenderPriority = 10 };
				sm.SetShaderParameter("u_badge_tex", _viewport.GetTexture());
				mat = sm;
			}
			else
			{
				mat = new StandardMaterial3D
				{
					AlbedoTexture = _viewport.GetTexture(),
					Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
					ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
					DisableFog = true,
					BillboardMode = BaseMaterial3D.BillboardModeEnum.Enabled,
					RenderPriority = 10
				};
			}

			_quad = new MeshInstance3D
			{
				Name = name,
				Visible = false,
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				Mesh = new QuadMesh { Size = new Vector2(widthMeters, heightMeters) },
				MaterialOverride = mat
			};
			parent.AddChild(_quad);
		}

		public void Update(bool visible, Vector3 worldPos, string text, Color accentColor)
		{
			_quad.Visible = visible;
			if (!visible) return;
			_quad.Position = worldPos;

			if (!string.Equals(_lastText, text, StringComparison.Ordinal) || !_lastAccent.IsEqualApprox(accentColor))
			{
				_lastText = text;
				_lastAccent = accentColor;
				_label.Text = text;
				_style.BorderColor = accentColor;
				_viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
			}
		}

		public void Hide()
		{
			_quad.Visible = false;
		}
	}

	/// <summary>
	/// 供上帝控制台或快捷测试在指定坐标立刻引爆一发震撼 3D 爆炸并引燃局部街区火势
	/// </summary>
	public void TriggerManualExplosion(SimulationEngine engine, float worldX, float worldZ, bool orbitalBeam = false)
	{
		float gy = engine.Layout.SampleTerrainHeight(worldX, worldZ);
		_vfxManager.SpawnVisualEvent(
			orbitalBeam ? DisasterVfxType.OrbitalBeam : DisasterVfxType.BombExplosion,
			worldX, worldZ, gy, radius: 26f);

		int idx = engine.Grid.ToCellIndex(worldX, worldZ);
		engine.Grid.FireIntensity[idx] = MathF.Max(engine.Grid.FireIntensity[idx], 0.88f);
		engine.Grid.SmokeDensity[idx] = MathF.Max(engine.Grid.SmokeDensity[idx], 0.72f);
	}

	/// <summary>
	/// 触发单条线索突破的 3D 庆典礼花与彩带飘落
	/// </summary>
	public void TriggerCelebrationBurst(SimulationEngine engine, float worldX, float worldZ, bool isGrandVictory)
	{
		float gy = engine.Layout.SampleTerrainHeight(worldX, worldZ);
		_vfxManager.SpawnCelebrationSalute(new Vector3(worldX, gy, worldZ), isGrandVictory);
	}

	/// <summary>
	/// 开启全城大捷多波次 3D 烟花雨盛典
	/// </summary>
	public void StartGrandCelebrationShow(SimulationEngine engine, float durationSec = 18.0f)
	{
		_vfxManager.StartGrandCelebrationShow(engine.Layout, durationSec);
	}

	/// <summary>
	/// 触发巨兽从东南树脂海湾破水登岸的白色水花浪圈
	/// </summary>
	public void TriggerWaterSplashRing(SimulationEngine engine, float worldX, float worldZ, float radius = 26f)
	{
		float gy = MathF.Max(engine.Layout.SampleTerrainHeight(worldX, worldZ), CityLayout.SeaLevelBaseY);
		_vfxManager.SpawnWaterSplashRing(new Vector3(worldX, gy, worldZ), radius);
	}

	/// <summary>
	/// 触发全灾种统一登场/满破拦截 3D 演出特效
	/// </summary>
	public void TriggerOnsetFamilyVfx(SimulationEngine engine, DisasterOnsetPlan plan, bool cloudCpuLite)
	{
		_vfxManager.PlayOnsetFamilyBurst(engine, plan, cloudCpuLite);
	}

	private void SyncRoadHeatmap(CityLayout layout)
	{
		var roads = layout.Roads;
		var mm = _roadHeatmapMmi.Multimesh;
		int idx = 0;

		for (int i = 0; i < roads.Edges.Count && idx < mm.InstanceCount; i++)
		{
			var e = roads.Edges[i];
			bool severe = e.Integrity <= 0.05f || e.IsDeadlocked || e.CongestionRatio > 0.75f;
			if (!ShowFullRoadHeatmap && !severe) continue;

			var na = roads.Nodes[e.FromNodeId];
			var nb = roads.Nodes[e.ToNodeId];
			float yA = RoadNetworkBeautifier.SampleOrthogonalTileSurfaceY(layout, na.X, na.Z, onSidewalk: false) + 0.12f;
			float yB = RoadNetworkBeautifier.SampleOrthogonalTileSurfaceY(layout, nb.X, nb.Z, onSidewalk: false) + 0.12f;

			// 按单向边右偏半幅，热力图可精准区分“北行堵死、南行畅通”的方向性拥堵！
			Vector3 pA = new(na.X, yA, na.Z);
			Vector3 pB = new(nb.X, yB, nb.Z);
			Vector3 mid = (pA + pB) * 0.5f;
			float len = MathF.Max(1f, (pB - pA).Length());

			Transform3D frame = BuildAlignedSegmentFrame(pA, pB, mid);
			Vector3 right = frame.Basis.X.Normalized();
			float offset = e.Type == RoadType.DirtTrack ? 0f : e.RoadWidthMeters * 0.25f;
			float stripWidth = e.Type == RoadType.DirtTrack ? e.RoadWidthMeters * 0.75f : e.RoadWidthMeters * 0.42f;

			Basis basis = frame.Basis.ScaledLocal(new Vector3(stripWidth, 1f, len));
			mm.SetInstanceTransform(idx, new Transform3D(basis, mid + right * offset));

			Color col = e.Integrity <= 0.05f
				? new Color(0.25f, 0.05f, 0.38f)
				: e.IsDeadlocked
					? new Color(0.82f, 0.08f, 0.48f)
					: e.CongestionRatio > 0.90f
						? new Color(0.96f, 0.22f, 0.20f)
						: e.CongestionRatio > 0.45f
							? new Color(0.98f, 0.74f, 0.14f)
							: new Color(0.16f, 0.76f, 0.48f);

			mm.SetInstanceColor(idx++, col);
		}

		mm.VisibleInstanceCount = idx;
	}

	private void SyncVehicles(IReadOnlyList<VehicleAgent> vehicles, CityLayout layout, float renderAlpha)
	{
		var typeCounters = new Dictionary<VehicleType, int>
		{
			[VehicleType.PrivateCar] = 0,
			[VehicleType.EvacuationBus] = 0,
			[VehicleType.EmergencyRescue] = 0,
			[VehicleType.OffRoad] = 0
		};
		var modelCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		foreach (string key in _vehicleModelPools.Keys)
			modelCounters[key] = 0;

		float yawOffsetRad = Mathf.DegToRad(VehicleYawOffsetDeg);

		for (int i = 0; i < vehicles.Count; i++)
		{
			var v = vehicles[i];
			(MultiMeshInstance3D Mmi, bool IsCustom, Vector3 ScaleVec) pool;
			int idx;

			if (!string.IsNullOrWhiteSpace(v.ModelId) && _vehicleModelPools.TryGetValue(v.ModelId, out var modelPool))
			{
				pool = modelPool;
				idx = modelCounters[v.ModelId];
				if (idx >= pool.Mmi.Multimesh.InstanceCount) continue;
				modelCounters[v.ModelId] = idx + 1;
			}
			else if (_vehiclePools.TryGetValue(v.Type, out var typePool))
			{
				pool = typePool;
				idx = typeCounters[v.Type];
				if (idx >= pool.Mmi.Multimesh.InstanceCount) continue;
				typeCounters[v.Type] = idx + 1;
			}
			else
			{
				continue;
			}

			var mm = pool.Mmi.Multimesh;
			SampleInterpolatedVehiclePose(v, renderAlpha, out float ix, out float iz, out float ihx, out float ihz);
			float yaw = Mathf.Atan2(ihx, ihz) + yawOffsetRad;
			// 按插值后车辆前后 2.2m 处真实地形高度差计算局部坡度俯仰角，确保爬弯道山路严丝合缝贴地
			float aheadY = layout.SampleTerrainHeight(ix + ihx * 2.2f, iz + ihz * 2.2f);
			float behindY = layout.SampleTerrainHeight(ix - ihx * 2.2f, iz - ihz * 2.2f);
			float pitch = -Mathf.Atan2(aheadY - behindY, 4.4f);

			float abandonTwist = v.IsDestroyed ? 0.65f : (v.IsAbandoned ? 0.34f : 0f);
			float rollTilt = v.IsDestroyed ? 0.28f : (v.IsAbandoned ? 0.05f : 0f);
			// 与道路逐段横截面丝带顶面精准对齐，斜坡上车轮 100% 稳踩路面不穿模
			float roadY = SampleRoadEdgeSurfaceY(layout, v.CurrentEdgeId, v.EdgeProgress, onSidewalk: false, ix, iz);
			float yPos = pool.IsCustom ? roadY : roadY + 0.72f;

			var basis = Basis.FromEuler(new Vector3(pitch, yaw + abandonTwist, rollTilt))
							 .ScaledLocal(pool.ScaleVec);
			mm.SetInstanceTransform(idx, new Transform3D(basis, new Vector3(ix, yPos, iz)));

			if (!pool.IsCustom)
			{
				Color col = v.IsDestroyed
					? new Color(0.10f, 0.10f, 0.12f)
					: (v.IsAbandoned ? new Color(0.32f, 0.35f, 0.40f) : v.Type switch
					{
						VehicleType.EvacuationBus   => new Color(0.22f, 0.74f, 0.97f),
						VehicleType.EmergencyRescue => new Color(0.95f, 0.22f, 0.22f),
						VehicleType.OffRoad         => new Color(0.32f, 0.78f, 0.42f),
						_                           => new Color(0.92f, 0.78f, 0.28f)
					});
				mm.SetInstanceColor(idx, col);
			}
		}

		foreach (var kv in _vehiclePools)
			kv.Value.Mmi.Multimesh.VisibleInstanceCount = typeCounters[kv.Key];
		foreach (var kv in _vehicleModelPools)
			kv.Value.Mmi.Multimesh.VisibleInstanceCount = modelCounters[kv.Key];
	}

	private void SyncKolMarkers(SimulationEngine engine, float renderAlpha)
	{
		var beaconMm = _kolBeaconMmi.Multimesh;
		var auraMm = _kolAuraMmi.Multimesh;
		var agents = engine.Agents;
		int idx = 0;

		for (int i = 0; i < agents.Count && idx < beaconMm.InstanceCount; i++)
		{
			var a = agents[i];
			if (!a.IsAlive || !a.IsKol) continue;

			var (ix, iz, gy, _) = SampleInterpolatedFocusTarget(engine, i, renderAlpha);
			float hover = 3.8f + Mathf.Sin(_clock * 4.0f + i) * 0.45f;
			float spin = _clock * 2.1f + i * 0.8f;

			Color col = a.IsPlayerAppointedKol
				? new Color(0.78f, 0.28f, 1.0f) // 玩家册封自定义思想：霓虹紫金
				: a.Ideology switch
				{
					KolIdeology.OrderlyEvacuation => new Color(0.15f, 0.82f, 1.0f), // 秩序撤离派：青蓝
					KolIdeology.FortifyAndHoard   => new Color(0.98f, 0.72f, 0.16f), // 囤货固守派：琥珀金
					KolIdeology.Denialist         => new Color(0.88f, 0.92f, 0.98f), // 否认辟谣派：银白
					KolIdeology.AnarchistLooter   => new Color(0.96f, 0.18f, 0.24f), // 末日掠夺派：猩红
					_                             => new Color(0.6f, 0.8f, 1.0f)
				};

			// 头顶旋转菱形信标（随追随人数微微变大）
			float bScale = 1.0f + MathF.Min(0.75f, a.FollowerCount * 0.015f);
			var beaconBasis = Basis.FromEuler(new Vector3(Mathf.Pi, spin, 0f)).Scaled(new Vector3(bScale, bScale, bScale));
			beaconMm.SetInstanceTransform(idx, new Transform3D(beaconBasis, new Vector3(ix, gy + hover, iz)));
			beaconMm.SetInstanceColor(idx, col);

			// 脚下派系布道影响圈（半径随影响力脉动展示）
			float pulse = 0.92f + 0.08f * Mathf.Sin(_clock * 2.5f + i);
			float auraR = MathF.Min(55f, a.KolInfluenceRadius * 0.45f) * pulse;
			var auraBasis = Basis.Identity.Scaled(new Vector3(auraR, 1.2f, auraR));
			auraMm.SetInstanceTransform(idx, new Transform3D(auraBasis, new Vector3(ix, gy + 0.42f, iz)));
			auraMm.SetInstanceColor(idx, col);

			idx++;
		}

		beaconMm.VisibleInstanceCount = idx;
		auraMm.VisibleInstanceCount = idx;
	}

	private void SyncBuiltShelters(SimulationEngine engine)
	{
		var domeMm = _shelterDomeMmi.Multimesh;
		var ringMm = _shelterRingMmi.Multimesh;
		var lightMm = _shelterBeaconMmi.Multimesh;
		var shelters = engine.BuiltShelters;
		var layout = engine.Layout;
		int idx = 0;

		for (int i = 0; i < shelters.Count && idx < domeMm.InstanceCount; i++)
		{
			var sh = shelters[i];
			if (!sh.IsOperational) continue;

			float gy = layout.SampleTerrainHeight(sh.X, sh.Z);
			float sizeMul = 1.0f + MathF.Min(0.45f, sh.ReinforceCount * 0.12f);

			Color domeCol = sh.Kind switch
			{
				ShelterKind.BioHermetic   => new Color(0.22f, 0.56f, 0.68f), // 医疗密封青蓝
				ShelterKind.ThermalCamp   => new Color(0.66f, 0.48f, 0.24f), // 抗寒保温暖棕
				ShelterKind.FirebreakFort => new Color(0.58f, 0.30f, 0.26f), // 防火防尸砖红
				_                         => new Color(0.36f, 0.41f, 0.48f)  // 防空洞钢筋混凝土灰
			};
			// 结构受损时逐渐发暗警示
			float dmgTint = 0.45f + 0.55f * sh.Integrity;
			domeCol = new Color(domeCol.R * dmgTint, domeCol.G * dmgTint, domeCol.B * dmgTint);

			var domeBasis = Basis.Identity.Scaled(new Vector3(sizeMul, sizeMul, sizeMul));
			domeMm.SetInstanceTransform(idx, new Transform3D(domeBasis, new Vector3(sh.X, gy + 1.15f * sizeMul, sh.Z)));
			domeMm.SetInstanceColor(idx, domeCol);

			Color statusCol = sh.Integrity >= 0.65f
				? new Color(0.22f, 0.92f, 0.62f) // 完好青绿
				: sh.Integrity >= 0.30f
					? new Color(0.98f, 0.76f, 0.20f) // 受损琥珀
					: new Color(0.98f, 0.26f, 0.24f); // 濒临坍塌赤红

			var ringBasis = Basis.Identity.Scaled(new Vector3(6.2f * sizeMul, 1.0f, 6.2f * sizeMul));
			ringMm.SetInstanceTransform(idx, new Transform3D(ringBasis, new Vector3(sh.X, gy + 0.24f, sh.Z)));
			ringMm.SetInstanceColor(idx, statusCol);

			float pulse = sh.OccupantCount > 0
				? (0.95f + 0.30f * Mathf.Sin(_clock * 4.8f + i))
				: (0.65f + 0.12f * Mathf.Sin(_clock * 2.2f + i));
			var lightBasis = Basis.Identity.Scaled(new Vector3(pulse, pulse, pulse));
			lightMm.SetInstanceTransform(idx, new Transform3D(lightBasis, new Vector3(sh.X, gy + 3.05f * sizeMul, sh.Z)));
			lightMm.SetInstanceColor(idx, statusCol);

			idx++;
		}

		domeMm.VisibleInstanceCount = idx;
		ringMm.VisibleInstanceCount = idx;
		lightMm.VisibleInstanceCount = idx;
	}

	private void SyncCivilizationRelics(SimulationEngine engine)
	{
		var beaconMm = _relicBeaconMmi.Multimesh;
		var ringMm = _relicRingMmi.Multimesh;
		var relics = engine.ActiveWorldRelics;
		var layout = engine.Layout;
		int idx = 0;

		for (int i = 0; i < relics.Count && idx < beaconMm.InstanceCount; i++)
		{
			var r = relics[i];
			if (r.IsCatalogedInArchive) continue;

			float gy = layout.SampleTerrainHeight(r.X, r.Z);
			bool lit = r.DiscoveredByCurrentGen || r.CreatedInCurrentRun;
			float pulse = lit
				? (1.0f + 0.14f * Mathf.Sin(_clock * 3.8f + i))
				: (0.75f + 0.08f * Mathf.Sin(_clock * 1.6f + i));

			Color col = !lit
				? new Color(0.55f, 0.44f, 0.28f) // 未发掘：暗淡青铜微光残迹
				: (!r.IsReadable
					? new Color(0.58f, 0.36f, 0.32f) // 已发掘但彻底损毁的无字残骸：暗红灰
					: r.CarrierType switch
					{
						Core.Simulation.Analytics.RelicCarrierType.RadioBeacon    => new Color(0.26f, 0.88f, 1.00f), // 电台信标：电波天青
						Core.Simulation.Analytics.RelicCarrierType.ShelterCapsule => new Color(1.00f, 0.84f, 0.30f), // 密封盒：鎏金
						Core.Simulation.Analytics.RelicCarrierType.EntrustedNote  => new Color(0.45f, 0.96f, 0.68f), // 托付手记：翡翠绿
						_                                                         => new Color(0.98f, 0.68f, 0.34f)  // 原址刻字：暖琥珀
					});

			float hScale = lit ? 1.15f * pulse : 0.62f;
			var beaconBasis = Basis.Identity.Scaled(new Vector3(lit ? 1.0f : 0.72f, hScale, lit ? 1.0f : 0.72f));
			beaconMm.SetInstanceTransform(idx, new Transform3D(beaconBasis, new Vector3(r.X, gy + 1.8f * hScale, r.Z)));
			beaconMm.SetInstanceColor(idx, col);

			float ringScale = lit ? (1.25f * pulse) : 0.80f;
			var ringBasis = Basis.Identity.Scaled(new Vector3(ringScale, 1.0f, ringScale));
			ringMm.SetInstanceTransform(idx, new Transform3D(ringBasis, new Vector3(r.X, gy + 0.28f, r.Z)));
			ringMm.SetInstanceColor(idx, col);

			idx++;
		}

		beaconMm.VisibleInstanceCount = idx;
		ringMm.VisibleInstanceCount = idx;
	}

	/// <summary>
	/// 建造城郊平坦停机坪（混凝土圆盘 + 警示黄环 + 白色 H 标线 + 4 角航空灯）与 3D 应急救援直升机
	/// </summary>
	private void BuildEvacuationHelipad(SimulationEngine engine)
	{
		_heliRoot = null;
		_heliMainRotor = null;
		_heliTailRotor = null;
		_heliBodyMat = null;
		_helipadLightMats.Clear();
		_heliDepartAnimSec = 0f;
		IsHeliTakeoffActive = false;
		_heliRotorAngle = 0f;

		var pad = engine.Helipad;
		var padRoot = new Node3D
		{
			Name = "EvacuationHelipadRoot",
			Position = new Vector3(pad.X, pad.BaseY, pad.Z)
		};
		_staticWorldRoot.AddChild(padRoot);

		// 1. 混凝土圆盘停机坪（直径 22m）
		var padDisc = new MeshInstance3D
		{
			Mesh = new CylinderMesh { TopRadius = 11.2f, BottomRadius = 12.0f, Height = 0.36f, RadialSegments = 24 },
			Position = new Vector3(0f, 0.18f, 0f),
			MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.24f, 0.27f, 0.32f), Roughness = 0.88f }
		};
		padRoot.AddChild(padDisc);

		// 2. 黄色外警示环
		var yellowRing = new MeshInstance3D
		{
			Mesh = new TorusMesh { InnerRadius = 8.4f, OuterRadius = 9.1f, Rings = 28, RingSegments = 8 },
			Position = new Vector3(0f, 0.38f, 0f),
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			MaterialOverride = new StandardMaterial3D { AlbedoColor = new Color(0.96f, 0.78f, 0.18f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded }
		};
		padRoot.AddChild(yellowRing);

		// 3. 白色 H 标线（三根扁条组成）
		var hMat = new StandardMaterial3D { AlbedoColor = new Color(0.96f, 0.98f, 1.0f), ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded };
		void AddHBar(Vector3 size, Vector3 pos)
		{
			padRoot.AddChild(new MeshInstance3D
			{
				Mesh = new BoxMesh { Size = size },
				Position = pos,
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				MaterialOverride = hMat
			});
		}
		AddHBar(new Vector3(1.1f, 0.08f, 8.0f), new Vector3(-2.6f, 0.38f, 0f));
		AddHBar(new Vector3(1.1f, 0.08f, 8.0f), new Vector3(2.6f, 0.38f, 0f));
		AddHBar(new Vector3(5.2f, 0.08f, 1.1f), new Vector3(0f, 0.38f, 0f));

		// 4. 四角航空导航闪烁灯
		for (int c = 0; c < 4; c++)
		{
			float ang = (c * 0.5f + 0.25f) * Mathf.Pi;
			var lm = new StandardMaterial3D
			{
				AlbedoColor = new Color(1.0f, 0.72f, 0.18f),
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
			};
			_helipadLightMats.Add(lm);
			padRoot.AddChild(new MeshInstance3D
			{
				Mesh = new SphereMesh { Radius = 0.45f, Height = 0.9f, RadialSegments = 8, Rings = 6 },
				Position = new Vector3(Mathf.Cos(ang) * 10.6f, 0.65f, Mathf.Sin(ang) * 10.6f),
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				MaterialOverride = lm
			});
		}

		// 5. 3D 应急救援直升机（红白双色机身 + 玻璃座舱 + 尾梁尾翼 + 双撬起落架 + 主/尾旋翼）
		_heliRoot = new Node3D { Name = "EvacHelicopter", Position = new Vector3(0f, 0.38f, 0f) };
		padRoot.AddChild(_heliRoot);

		_heliBodyMat = new StandardMaterial3D { AlbedoColor = new Color(0.92f, 0.22f, 0.18f), Roughness = 0.42f, Metallic = 0.2f };
		var whiteMat = new StandardMaterial3D { AlbedoColor = new Color(0.95f, 0.96f, 0.98f), Roughness = 0.45f };
		var glassMat = new StandardMaterial3D { AlbedoColor = new Color(0.14f, 0.32f, 0.48f), Roughness = 0.15f, Metallic = 0.5f };
		var darkMat = new StandardMaterial3D { AlbedoColor = new Color(0.16f, 0.18f, 0.22f), Roughness = 0.7f };

		// 主机身与顶部白带
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(3.2f, 2.2f, 6.4f) }, Position = new Vector3(0f, 2.1f, 0f), MaterialOverride = _heliBodyMat });
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(3.3f, 0.55f, 5.2f) }, Position = new Vector3(0f, 2.3f, 0.2f), MaterialOverride = whiteMat });
		// 驾驶舱前挡风玻璃
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(2.9f, 1.35f, 1.8f) }, Position = new Vector3(0f, 2.15f, -2.75f), MaterialOverride = glassMat });
		// 尾梁与垂直尾翼
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.85f, 0.95f, 6.2f) }, Position = new Vector3(0f, 2.5f, 6.0f), MaterialOverride = _heliBodyMat });
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.35f, 2.5f, 1.4f) }, Position = new Vector3(0f, 3.4f, 8.8f), MaterialOverride = whiteMat });
		// 双撬式起落架
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.28f, 0.25f, 5.6f) }, Position = new Vector3(-1.45f, 0.25f, -0.2f), MaterialOverride = darkMat });
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.28f, 0.25f, 5.6f) }, Position = new Vector3(1.45f, 0.25f, -0.2f), MaterialOverride = darkMat });
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.22f, 1.0f, 0.22f) }, Position = new Vector3(-1.35f, 0.75f, -1.6f), MaterialOverride = darkMat });
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.22f, 1.0f, 0.22f) }, Position = new Vector3(1.35f, 0.75f, -1.6f), MaterialOverride = darkMat });
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.22f, 1.0f, 0.22f) }, Position = new Vector3(-1.35f, 0.75f, 1.4f), MaterialOverride = darkMat });
		_heliRoot.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.22f, 1.0f, 0.22f) }, Position = new Vector3(1.35f, 0.75f, 1.4f), MaterialOverride = darkMat });

		// 主旋翼轴 + 十字长桨叶（12m 翼展）
		_heliMainRotor = new Node3D { Name = "MainRotor", Position = new Vector3(0f, 3.65f, 0.2f) };
		_heliRoot.AddChild(_heliMainRotor);
		_heliMainRotor.AddChild(new MeshInstance3D { Mesh = new CylinderMesh { TopRadius = 0.25f, BottomRadius = 0.3f, Height = 0.85f }, Position = new Vector3(0f, -0.2f, 0f), MaterialOverride = darkMat });
		_heliMainRotor.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(12.2f, 0.12f, 0.45f) }, MaterialOverride = darkMat });
		_heliMainRotor.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.45f, 0.12f, 12.2f) }, MaterialOverride = darkMat });

		// 尾旋翼
		_heliTailRotor = new Node3D { Name = "TailRotor", Position = new Vector3(0.45f, 3.55f, 8.9f) };
		_heliRoot.AddChild(_heliTailRotor);
		_heliTailRotor.AddChild(new MeshInstance3D { Mesh = new BoxMesh { Size = new Vector3(0.10f, 2.4f, 0.24f) }, MaterialOverride = darkMat });
	}

	private void SyncEvacuationHelipad(SimulationEngine engine, float deltaSec)
	{
		if (_heliRoot == null) return;
		var pad = engine.Helipad;

		// 四角航空导航灯按状态闪烁
		float blink = 0.55f + 0.45f * Mathf.Sin(_clock * (pad.State == EvacAircraftState.WarmingUp ? 10f : 3.2f));
		Color lightCol = pad.State switch
		{
			EvacAircraftState.ReadyBoarding => new Color(0.22f * blink, 0.96f * blink, 0.55f * blink),
			EvacAircraftState.WarmingUp     => new Color(0.28f * blink, 0.88f * blink, 1.00f * blink),
			EvacAircraftState.Destroyed     => new Color(0.95f * blink, 0.20f * blink, 0.18f * blink),
			EvacAircraftState.Departed      => new Color(0.32f, 0.36f, 0.42f),
			_                               => new Color(1.00f * blink, 0.72f * blink, 0.18f * blink)
		};
		for (int i = 0; i < _helipadLightMats.Count; i++)
			_helipadLightMats[i].AlbedoColor = lightCol;

		switch (pad.State)
		{
			case EvacAircraftState.StandbyRefueling:
				_heliRoot.Visible = true;
				_heliRoot.Position = new Vector3(0f, 0.38f, 0f);
				_heliRoot.Rotation = Vector3.Zero;
				break;

			case EvacAircraftState.ReadyBoarding:
				_heliRoot.Visible = true;
				_heliRoot.Position = new Vector3(0f, 0.38f, 0f);
				_heliRoot.Rotation = Vector3.Zero;
				_heliRotorAngle += deltaSec * 6.5f;
				if (_heliMainRotor != null) _heliMainRotor.Rotation = new Vector3(0f, _heliRotorAngle, 0f);
				if (_heliTailRotor != null) _heliTailRotor.Rotation = new Vector3(_heliRotorAngle * 2.2f, 0f, 0f);
				break;

			case EvacAircraftState.WarmingUp:
				_heliRoot.Visible = true;
				IsHeliTakeoffActive = false;
				float jitter = Mathf.Sin(_clock * 38f) * 0.06f;
				_heliRoot.Position = new Vector3(0f, 0.42f + MathF.Abs(jitter), 0f);
				_heliRoot.Rotation = new Vector3(0f, 0f, jitter * 0.3f);
				_heliRotorAngle += deltaSec * 24.0f;
				if (_heliMainRotor != null) _heliMainRotor.Rotation = new Vector3(0f, _heliRotorAngle, 0f);
				if (_heliTailRotor != null) _heliTailRotor.Rotation = new Vector3(_heliRotorAngle * 2.5f, 0f, 0f);
				break;

			case EvacAircraftState.Departed:
				_heliDepartAnimSec += deltaSec;
				if (_heliDepartAnimSec >= 9.0f)
				{
					// 已飞离天际，停机坪永久清空
					IsHeliTakeoffActive = false;
					_heliRoot.Visible = false;
				}
				else
				{
					IsHeliTakeoffActive = true;
					_heliRoot.Visible = true;
					float t = _heliDepartAnimSec;
					float climbY = 0.45f + t * t * 2.15f;
					// 先垂直拔起，随后朝西南城市上空对角线飞掠拉远，形成震撼的城市全景航拍感
					float moveDist = MathF.Max(0f, t - 1.2f) * MathF.Max(0f, t - 1.2f) * 3.1f;
					float moveX = -moveDist * 0.72f;
					float moveZ = moveDist * 0.69f;
					float pitchForward = Math.Clamp((t - 1.0f) * 0.08f, 0f, 0.24f);
					float yawToCity = MathF.Atan2(-0.72f, 0.69f) + MathF.PI;
					_heliRoot.Position = new Vector3(moveX, climbY, moveZ);
					_heliRoot.Rotation = new Vector3(-pitchForward, yawToCity, 0f);
					_heliRotorAngle += deltaSec * 32.0f;
					if (_heliMainRotor != null) _heliMainRotor.Rotation = new Vector3(0f, _heliRotorAngle, 0f);
					if (_heliTailRotor != null) _heliTailRotor.Rotation = new Vector3(_heliRotorAngle * 2.8f, 0f, 0f);
				}
				break;

			case EvacAircraftState.Destroyed:
				_heliRoot.Visible = true;
				IsHeliTakeoffActive = false;
				_heliRoot.Position = new Vector3(1.5f, 0.28f, 0.8f);
				_heliRoot.Rotation = new Vector3(0.18f, 0.55f, 0.36f);
				if (_heliBodyMat != null)
					_heliBodyMat.AlbedoColor = new Color(0.16f, 0.14f, 0.14f);
				break;
		}
	}
}
