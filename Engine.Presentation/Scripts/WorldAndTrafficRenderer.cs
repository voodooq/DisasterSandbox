using System;
using System.Collections.Generic;
using Core.Simulation;
using Core.Simulation.Agents;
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
	private float _heliRotorAngle;
	private DisasterVfxManager _vfxManager = null!;
	private MeshInstance3D _selectionRing = null!;

	private readonly Dictionary<VehicleType, (MultiMeshInstance3D Mmi, bool IsCustom, Vector3 ScaleVec)> _vehiclePools = new();
	private float _clock;

	public override void _Ready()
	{
		AutoLoadKenneyAssetsIfEmpty();

		_staticWorldRoot = new Node3D { Name = "StaticWorld" };
		AddChild(_staticWorldRoot);

		// 1. 动态道路压力热力覆盖条（略高于真实柏油路面，零 Z-Fighting）
		_roadHeatmapMmi = CreatePool(this, "RoadHeatmapOverlay", new BoxMesh { Size = new Vector3(1f, 0.08f, 1f) }, 512, useInstanceColor: true, unshaded: true, transparentAlpha: 0.62f);

		// 2. 四类载具精准比例渲染池（按实测 Kenney 包围盒 1:1 匹配 3.5m 车道与 1.75m 人物）
		InitVehiclePool(VehicleType.PrivateCar,      PrivateCarMesh,      new Vector3(1.9f, 1.4f, 4.1f), new Vector3(VehicleModelScale, VehicleModelScale, VehicleModelScale));
		InitVehiclePool(VehicleType.EvacuationBus,   EvacuationBusMesh,   new Vector3(2.5f, 2.7f, 7.6f), new Vector3(VehicleModelScale * 1.18f, VehicleModelScale * 1.25f, VehicleModelScale * 1.55f));
		InitVehiclePool(VehicleType.EmergencyRescue, EmergencyRescueMesh, new Vector3(2.3f, 2.5f, 5.4f), new Vector3(VehicleModelScale * 1.08f, VehicleModelScale * 1.08f, VehicleModelScale * 1.08f));
		InitVehiclePool(VehicleType.OffRoad,         OffRoadMesh,         new Vector3(2.1f, 1.8f, 4.4f), new Vector3(VehicleModelScale * 1.05f, VehicleModelScale * 1.08f, VehicleModelScale * 1.05f));

		// 3. 升级版 GPU Shader 灾难特效管理器（摇曳火海、翻滚火光浓烟、爆炸火球/冲击波/火星/轨道光柱）
		_vfxManager = new DisasterVfxManager { Name = "DisasterVfxManager" };
		AddChild(_vfxManager);

		// 4. 意见领袖（KOL）3D 头顶旋转皇冠信标与脚底影响范围光环（按思想阵营着色，关闭投射阴影防止地面穿帮黑影）
		var beaconMesh = new PrismMesh { Size = new Vector3(1.5f, 2.2f, 1.5f) };
		_kolBeaconMmi = CreatePool(this, "KolBeacons", beaconMesh, 32, useInstanceColor: true, unshaded: true);
		_kolBeaconMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		var auraMesh = new TorusMesh { InnerRadius = 0.92f, OuterRadius = 1.0f, Rings = 24, RingSegments = 6 };
		_kolAuraMmi = CreatePool(this, "KolInfluenceAuras", auraMesh, 32, useInstanceColor: true, unshaded: true, transparentAlpha: 0.42f);
		_kolAuraMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		// 4.5 NPC 自建郊区防空地堡 3D 可视化池（宽厚半埋加固装甲穹顶 + 地堡基座边界圈 + 顶部呼吸状态灯）
		var domeMesh = new CylinderMesh { TopRadius = 3.6f, BottomRadius = 5.4f, Height = 2.8f, RadialSegments = 12 };
		_shelterDomeMmi = CreatePool(this, "BuiltShelterDomes", domeMesh, 16, useInstanceColor: true, unshaded: false);

		var shRingMesh = new TorusMesh { InnerRadius = 0.94f, OuterRadius = 1.0f, Rings = 28, RingSegments = 6 };
		_shelterRingMmi = CreatePool(this, "BuiltShelterRings", shRingMesh, 16, useInstanceColor: true, unshaded: true, transparentAlpha: 0.36f);
		_shelterRingMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		var shLightMesh = new SphereMesh { Radius = 0.65f, Height = 1.3f, RadialSegments = 8, Rings = 6 };
		_shelterBeaconMmi = CreatePool(this, "BuiltShelterBeacons", shLightMesh, 16, useInstanceColor: true, unshaded: true);
		_shelterBeaconMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		// 4.6 跨世代物理遗物废墟信标池（未发掘显示暗淡微光，本轮 NPC 实地发掘后点亮）
		var relicMesh = new CylinderMesh { TopRadius = 0.25f, BottomRadius = 0.72f, Height = 3.6f, RadialSegments = 6 };
		_relicBeaconMmi = CreatePool(this, "CivilizationRelicBeacons", relicMesh, 24, useInstanceColor: true, unshaded: true, transparentAlpha: 0.78f);
		_relicBeaconMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		var relicRingMesh = new TorusMesh { InnerRadius = 1.6f, OuterRadius = 2.0f, Rings = 20, RingSegments = 6 };
		_relicRingMmi = CreatePool(this, "CivilizationRelicRings", relicRingMesh, 24, useInstanceColor: true, unshaded: true, transparentAlpha: 0.48f);
		_relicRingMmi.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;

		// 5. 选中 NPC 的高亮光环（关闭阴影）
		_selectionRing = new MeshInstance3D
		{
			Name = "SelectionRing",
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Mesh = new TorusMesh { InnerRadius = 1.2f, OuterRadius = 1.75f, Rings = 16, RingSegments = 8 },
			MaterialOverride = new StandardMaterial3D
			{
				AlbedoColor = new Color(0.22f, 0.85f, 1.0f),
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
			}
		};
		AddChild(_selectionRing);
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

	private void InitVehiclePool(VehicleType type, Mesh? customMesh, Vector3 fallbackBoxSize, Vector3 customScale)
	{
		bool isCustom = customMesh != null;
		Mesh mesh = customMesh ?? new BoxMesh { Size = fallbackBoxSize };
		var mmi = CreatePool(this, $"Vehicles_{type}", mesh, 600, useInstanceColor: !isCustom);
		_vehiclePools[type] = (mmi, isCustom, isCustom ? customScale : Vector3.One);
	}

	private static MultiMeshInstance3D CreatePool(
		Node parent,
		string name,
		Mesh mesh,
		int maxCount,
		bool useInstanceColor,
		bool unshaded = false,
		float transparentAlpha = 1.0f)
	{
		var mmi = new MultiMeshInstance3D { Name = name };
		if (useInstanceColor)
		{
			var mat = new StandardMaterial3D
			{
				VertexColorUseAsAlbedo = true,
				Roughness = 0.80f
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
	/// 严格依据 Core.Simulation.CityLayout 构建 3D 起伏地形、真实柏油街道/人行道/标线、零占道建筑与树林
	/// </summary>
	public void RebuildStaticWorld(SimulationEngine engine)
	{
		foreach (Node child in _staticWorldRoot.GetChildren())
			child.QueueFree();

		_vfxManager?.ResetAll();

		var layout = engine.Layout;

		BuildTerrainMesh(layout);
		BuildStaticRoadNetwork(layout);
		BuildLayoutBuildings(layout);
		BuildTrees(layout);
		BuildLandmarkMarkers(layout);
		BuildEvacuationHelipad(engine);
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
			MaterialOverride = new StandardMaterial3D
			{
				VertexColorUseAsAlbedo = true,
				Roughness = 0.95f
			}
		};
		_staticWorldRoot.AddChild(terrainInstance);
	}

	private static Color PickTerrainColor(CityLayout layout, float wx, float wz, float h)
	{
		ZoneType zone = layout.ClassifyZone(wx, wz);
		if (zone == ZoneType.CentralPark)
			return new Color(0.20f, 0.46f, 0.24f);
		if (zone == ZoneType.UrbanCore)
			return new Color(0.25f, 0.27f, 0.31f);

		// 柔和低频连续草色（彻底移除生硬棋盘格色块与生硬区界阶跃，消灭路边大块深浅绿三角锯齿！）
		float wave = 0.5f + 0.5f * MathF.Sin(wx * 0.022f) * MathF.Cos(wz * 0.022f);
		Color lushGrass = new Color(0.22f, 0.43f, 0.23f).Lerp(new Color(0.27f, 0.46f, 0.25f), wave);
		Color highlandGrass = new Color(0.19f, 0.40f, 0.23f);

		if (h <= 9.0f)
		{
			float t = Math.Clamp(h / 9.0f, 0f, 1f);
			float sm = t * t * (3f - 2f * t);
			return lushGrass.Lerp(highlandGrass, sm * 0.65f);
		}
		if (h < 22.0f)
		{
			float t = Math.Clamp((h - 9.0f) / 13.0f, 0f, 1f);
			return highlandGrass.Lerp(new Color(0.15f, 0.31f, 0.18f), t);
		}
		if (h < 38.0f)
		{
			float t = Math.Clamp((h - 22.0f) / 16.0f, 0f, 1f);
			return new Color(0.15f, 0.31f, 0.18f).Lerp(new Color(0.38f, 0.40f, 0.43f), t);
		}
		float snowT = Math.Clamp((h - 38.0f) / 12.0f, 0f, 1f);
		return new Color(0.38f, 0.40f, 0.43f).Lerp(new Color(0.74f, 0.78f, 0.82f), snowT);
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
		// 商业超市（暖金）与市中心医院（青绿）：改为无阴影贴地微光环，彻底移除悬空大球与突兀黑影
		AddGroundLandmarkRing("SupermarketGroundRing", layout.SupermarketPoint.X, layout.SupermarketPoint.Z, layout.SampleTerrainHeight(layout.SupermarketPoint.X, layout.SupermarketPoint.Z) + 0.14f, new Color(0.98f, 0.76f, 0.22f, 0.55f));
		AddGroundLandmarkRing("HospitalGroundRing", layout.HospitalPoint.X, layout.HospitalPoint.Z, layout.SampleTerrainHeight(layout.HospitalPoint.X, layout.HospitalPoint.Z) + 0.14f, new Color(0.22f, 0.90f, 0.78f, 0.55f));

		// 在城市中央环岛广场核心建造实体地标「📚 城市抗灾资料馆」（暖白石阶 + 蓝金穹顶主馆 + 无阴影知识灯环）
		BuildArchiveLibraryLandmark(layout);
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
			Mesh = new TorusMesh { InnerRadius = 11.4f, OuterRadius = 12.1f, Rings = 28, RingSegments = 6 },
			MaterialOverride = new StandardMaterial3D
			{
				AlbedoColor = new Color(0.32f, 0.85f, 1.0f, 0.58f),
				Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
			}
		});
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

	public void BindSceneAtmosphere(WorldEnvironment? worldEnv, DirectionalLight3D? sunLight, GodCameraController? camera)
	{
		_vfxManager?.BindSceneAtmosphere(worldEnv, sunLight, camera);
	}

	public void SyncDynamicWorld(SimulationEngine engine, int selectedNpcId, float deltaSec)
	{
		_clock += deltaSec;
		SyncRoadHeatmap(engine.Layout);
		SyncVehicles(engine.Vehicles, engine.Layout);
		SyncKolMarkers(engine);
		SyncBuiltShelters(engine);
		SyncCivilizationRelics(engine);
		SyncEvacuationHelipad(engine, deltaSec);
		_vfxManager.Sync(engine, deltaSec);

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
				float y = SampleNpcFootY(sel, engine.Layout, engine.NavGrid);
				float pulse = 1.0f + Mathf.Sin(_clock * 6f) * 0.15f;
				_selectionRing.Visible = true;
				_selectionRing.Position = new Vector3(sel.X, y + 0.14f, sel.Z);
				_selectionRing.Scale = new Vector3(pulse, 1f, pulse);
			}
		}
		else
		{
			_selectionRing.Visible = false;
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

	private void SyncVehicles(IReadOnlyList<VehicleAgent> vehicles, CityLayout layout)
	{
		var roads = layout.Roads;
		var counters = new Dictionary<VehicleType, int>
		{
			[VehicleType.PrivateCar] = 0,
			[VehicleType.EvacuationBus] = 0,
			[VehicleType.EmergencyRescue] = 0,
			[VehicleType.OffRoad] = 0
		};

		float yawOffsetRad = Mathf.DegToRad(VehicleYawOffsetDeg);

		for (int i = 0; i < vehicles.Count; i++)
		{
			var v = vehicles[i];
			if (!_vehiclePools.TryGetValue(v.Type, out var pool)) continue;
			var mm = pool.Mmi.Multimesh;
			int idx = counters[v.Type];
			if (idx >= mm.InstanceCount) continue;

			float yaw = Mathf.Atan2(v.HeadingX, v.HeadingZ) + yawOffsetRad;
			// 按车辆前后 2.2m 处真实地形高度差计算局部坡度俯仰角，确保爬弯道山路严丝合缝贴地
			float aheadY = layout.SampleTerrainHeight(v.X + v.HeadingX * 2.2f, v.Z + v.HeadingZ * 2.2f);
			float behindY = layout.SampleTerrainHeight(v.X - v.HeadingX * 2.2f, v.Z - v.HeadingZ * 2.2f);
			float pitch = -Mathf.Atan2(aheadY - behindY, 4.4f);

			float abandonTwist = v.IsDestroyed ? 0.65f : (v.IsAbandoned ? 0.34f : 0f);
			float rollTilt = v.IsDestroyed ? 0.28f : (v.IsAbandoned ? 0.05f : 0f);
			// 与道路逐段横截面丝带顶面精准对齐，斜坡上车轮 100% 稳踩路面不穿模
			float roadY = SampleRoadEdgeSurfaceY(layout, v.CurrentEdgeId, v.EdgeProgress, onSidewalk: false, v.X, v.Z);
			float yPos = pool.IsCustom ? roadY : roadY + 0.72f;

			var basis = Basis.FromEuler(new Vector3(pitch, yaw + abandonTwist, rollTilt))
							 .Scaled(pool.ScaleVec);
			mm.SetInstanceTransform(idx, new Transform3D(basis, new Vector3(v.X, yPos, v.Z)));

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

			counters[v.Type] = idx + 1;
		}

		foreach (var kv in _vehiclePools)
			kv.Value.Mmi.Multimesh.VisibleInstanceCount = counters[kv.Key];
	}

	private void SyncKolMarkers(SimulationEngine engine)
	{
		var beaconMm = _kolBeaconMmi.Multimesh;
		var auraMm = _kolAuraMmi.Multimesh;
		var agents = engine.Agents;
		var layout = engine.Layout;
		int idx = 0;

		for (int i = 0; i < agents.Count && idx < beaconMm.InstanceCount; i++)
		{
			var a = agents[i];
			if (!a.IsAlive || !a.IsKol) continue;

			float gy = SampleNpcFootY(a, layout, engine.NavGrid);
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
			beaconMm.SetInstanceTransform(idx, new Transform3D(beaconBasis, new Vector3(a.X, gy + hover, a.Z)));
			beaconMm.SetInstanceColor(idx, col);

			// 脚下派系布道影响圈（半径随影响力脉动展示）
			float pulse = 0.92f + 0.08f * Mathf.Sin(_clock * 2.5f + i);
			float auraR = MathF.Min(55f, a.KolInfluenceRadius * 0.45f) * pulse;
			var auraBasis = Basis.Identity.Scaled(new Vector3(auraR, 1.2f, auraR));
			auraMm.SetInstanceTransform(idx, new Transform3D(auraBasis, new Vector3(a.X, gy + 0.42f, a.Z)));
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
					_heliRoot.Visible = false;
				}
				else
				{
					_heliRoot.Visible = true;
					float t = _heliDepartAnimSec;
					float climbY = 0.45f + t * t * 1.9f;
					float forwardZ = -(MathF.Max(0f, t - 1.5f) * MathF.Max(0f, t - 1.5f) * 2.8f);
					float pitchForward = Math.Clamp((t - 1.2f) * 0.08f, 0f, 0.24f);
					_heliRoot.Position = new Vector3(0f, climbY, forwardZ);
					_heliRoot.Rotation = new Vector3(-pitchForward, 0f, 0f);
					_heliRotorAngle += deltaSec * 32.0f;
					if (_heliMainRotor != null) _heliMainRotor.Rotation = new Vector3(0f, _heliRotorAngle, 0f);
					if (_heliTailRotor != null) _heliTailRotor.Rotation = new Vector3(_heliRotorAngle * 2.8f, 0f, 0f);
				}
				break;

			case EvacAircraftState.Destroyed:
				_heliRoot.Visible = true;
				_heliRoot.Position = new Vector3(1.5f, 0.28f, 0.8f);
				_heliRoot.Rotation = new Vector3(0.18f, 0.55f, 0.36f);
				if (_heliBodyMat != null)
					_heliBodyMat.AlbedoColor = new Color(0.16f, 0.14f, 0.14f);
				break;
		}
	}
}
