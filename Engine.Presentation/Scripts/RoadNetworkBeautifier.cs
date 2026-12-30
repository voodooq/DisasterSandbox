using System;
using System.Collections.Generic;
using Core.Simulation.Traffic;
using Core.Simulation.World;
using Godot;

namespace Engine.Presentation.World;

/// <summary>
/// 基于 4-bit 邻接掩码（N=1, E=2, S=4, W=8）的 Kenney City Kit (Roads) 模块化自动拼路器：
/// 1. 每个正交路格 (gx, gz) 唯一占用一个 20m × 20m 网格，物理上 100% 消除路面重叠与 Z-Fighting；
/// 2. 依据实测 Kenney GLB 默认朝向精确查表旋转：
///    - 直道/斑马线 (road-straight / road-crossing): 默认 E|W (10) -> 0°, N|S (5) -> +90°
///    - 圆角弯道 (road-bend): 默认 S|W (12) -> 0°, E|S (6) -> +90°, N|E (3) -> 180°, N|W (9) -> -90°
///    - 丁字路口 (road-intersection): 默认 E|S|W (14) -> 0°, N|S|W (13) -> -90°, N|E|W (11) -> 180°, N|E|S (7) -> +90°
///    - 十字路口 (road-crossroad / road-crossroad-line): N|E|S|W (15) -> 0°
///    - 断头路 (road-end-round): 默认 E (2) -> 0°, N (1) -> +90°, W (8) -> 180°, S (4) -> -90°
/// 3. 上坡路段（北山安全区通道与起伏郊区）优先采用 road-slant-flat.glb 按真实两端口高差精确缩放并配防悬空路基座；
/// 4. 克制点缀悬臂红绿灯、现代路灯、高速龙门牌与郊区电线杆（严格立于 ±9.5m 路缘外侧，避开行人、车辆与建筑）；
/// 5. 若本地未放置 Kenney GLB 资产，自动优雅回落至零重叠正交程序化路块，确保开箱即可运行。
/// </summary>
public sealed class RoadNetworkBeautifier
{
	public const float FlatTileBaseLift = 0.06f;
	public const float FlatTileScaleY = 12.0f;                 // 原生路面 y=0.010 -> 0.12m, 人行道 y=0.020 -> 0.24m
	public const float RoadSurfaceOffset = FlatTileBaseLift + 0.010f * FlatTileScaleY;     // +0.18m
	public const float SidewalkCurbHeight = 0.010f * FlatTileScaleY;                       // +0.12m
	public const float SidewalkSurfaceOffset = FlatTileBaseLift + 0.020f * FlatTileScaleY; // +0.30m
	public const float SlopeThresholdMeters = 0.22f;

	// 模块化道路瓦片模型
	private Mesh? _roadStraight;
	private Mesh? _roadCrossing;
	private Mesh? _roadBend;
	private Mesh? _roadIntersection;
	private Mesh? _roadCrossroad;
	private Mesh? _roadCrossroadLine;
	private Mesh? _roadEndRound;
	private Mesh? _roadEnd;
	private Mesh? _roadSquare;
	private Mesh? _roadSlantFlat;

	// 街道小品模型
	private Mesh? _trafficLightHanging;
	private Mesh? _lightCurved;
	private Mesh? _lightCurvedDouble;
	private Mesh? _lightSquare;
	private Mesh? _electricityPoleSingle;
	private Mesh? _signHighwayDetailed;
	private Mesh? _signHighway;
	private Mesh? _signWarning;
	private Mesh? _constructionCone;

	private readonly List<MultiMeshInstance3D> _spawnedBatches = new(24);
	private Material? _weatherOverlayMat;
	private bool _assetsLoaded;

	public bool HasModularRoadAssets => _roadStraight != null && _roadBend != null && _roadIntersection != null && _roadCrossroad != null;

	/// <summary>
	/// 将全域风化与世界空间积雪/积沙覆盖层同步挂载至全部路面与街道小品 MultiMesh
	/// </summary>
	public void ApplyWeatherOverlay(Material? overlayMat)
	{
		_weatherOverlayMat = overlayMat;
		for (int i = 0; i < _spawnedBatches.Count; i++)
		{
			var mmi = _spawnedBatches[i];
			if (GodotObject.IsInstanceValid(mmi))
				mmi.MaterialOverlay = overlayMat;
		}
	}

	public void EnsureAssetsLoaded()
	{
		if (_assetsLoaded) return;
		_assetsLoaded = true;

		const string r = "res://Assets/Models/Roads/";
		_roadStraight      = GlbMeshExtractor.ExtractMergedMesh(r + "road-straight.glb");
		_roadCrossing      = GlbMeshExtractor.ExtractMergedMesh(r + "road-crossing.glb");
		_roadBend          = GlbMeshExtractor.ExtractMergedMesh(r + "road-bend.glb");
		_roadIntersection  = GlbMeshExtractor.ExtractMergedMesh(r + "road-intersection.glb");
		_roadCrossroad     = GlbMeshExtractor.ExtractMergedMesh(r + "road-crossroad.glb");
		_roadCrossroadLine = GlbMeshExtractor.ExtractMergedMesh(r + "road-crossroad-line.glb");
		_roadEndRound      = GlbMeshExtractor.ExtractMergedMesh(r + "road-end-round.glb");
		_roadEnd           = GlbMeshExtractor.ExtractMergedMesh(r + "road-end.glb");
		_roadSquare        = GlbMeshExtractor.ExtractMergedMesh(r + "road-square.glb");
		_roadSlantFlat     = GlbMeshExtractor.ExtractMergedMesh(r + "road-slant-flat.glb");

		_trafficLightHanging   = GlbMeshExtractor.ExtractMergedMesh(r + "traffic-light-hanging.glb");
		_lightCurved           = GlbMeshExtractor.ExtractMergedMesh(r + "light-curved.glb");
		_lightCurvedDouble     = GlbMeshExtractor.ExtractMergedMesh(r + "light-curved-double.glb");
		_lightSquare           = GlbMeshExtractor.ExtractMergedMesh(r + "light-square.glb");
		_electricityPoleSingle = GlbMeshExtractor.ExtractMergedMesh(r + "electricity-pole-single.glb");
		_signHighwayDetailed   = GlbMeshExtractor.ExtractMergedMesh(r + "sign-highway-detailed.glb");
		_signHighway           = GlbMeshExtractor.ExtractMergedMesh(r + "sign-highway.glb");
		_signWarning           = GlbMeshExtractor.ExtractMergedMesh(r + "road-sign-warning.glb");
		_constructionCone      = GlbMeshExtractor.ExtractMergedMesh(r + "construction-cone.glb");

		int tileLoaded = 0;
		Mesh?[] tiles = { _roadStraight, _roadCrossing, _roadBend, _roadIntersection, _roadCrossroad, _roadEndRound, _roadSlantFlat };
		for (int i = 0; i < tiles.Length; i++) if (tiles[i] != null) tileLoaded++;

		GD.Print($"[RoadNetworkBeautifier] Kenney City Kit (Roads) 4-bit 模块化拼路就绪: 核心路块={tileLoaded}/{tiles.Length}, 小品={( _lightCurved != null ? "已加载" : "未放置" )}");
	}

	/// <summary>
	/// 依据 4-bit 邻接位掩码将每个正交路格解析为对应 Kenney 路块类别与精准绕 +Y 旋转角（度）
	/// </summary>
	public static (string TileKind, float RotYDeg) ResolveTileMeshAndRotation(byte mask, bool isCrosswalk)
	{
		return mask switch
		{
			// 十字路口 (N|E|S|W)
			15 => ("crossroad", 0f),

			// 丁字路口（road-intersection 默认开口 E|S|W = 14，缺 N）
			14 => ("intersection",   0f),
			13 => ("intersection", -90f),
			11 => ("intersection", 180f),
			7  => ("intersection",  90f),

			// 直道 / 克制斑马线（road-straight / road-crossing 默认开口 E|W = 10）
			10 => (isCrosswalk ? "crossing" : "straight",  0f),
			5  => (isCrosswalk ? "crossing" : "straight", 90f),

			// 90° 圆角弯道（road-bend 默认开口 S|W = 12）
			12 => ("bend",   0f),
			6  => ("bend",  90f),
			3  => ("bend", 180f),
			9  => ("bend", -90f),

			// 断头路（road-end-round 默认开口 E = 2）
			2 => ("end",   0f),
			1 => ("end",  90f),
			8 => ("end", 180f),
			4 => ("end", -90f),

			// 孤立格
			_ => ("square", 0f)
		};
	}

	/// <summary>
	/// 与模块拼路完全同源的单点路面/人行道高程采样（直接绑定 CityLayout.SampleDesignRoadBaseY 连续路基函数，零台阶零浮空）
	/// </summary>
	public static float SampleOrthogonalTileSurfaceY(CityLayout layout, float worldX, float worldZ, bool onSidewalk)
	{
		float localY = layout.SampleTerrainHeight(worldX, worldZ);
		float designBaseY = layout.SampleDesignRoadBaseY(worldX, worldZ);
		float surfLift = onSidewalk ? SidewalkSurfaceOffset : RoadSurfaceOffset;
		return MathF.Max(designBaseY + surfLift, localY + 0.08f);
	}

	private static float SampleFlatTileBaseY(CityLayout layout, float cx, float cz, float half)
	{
		float span = half * 0.78f;
		float h = layout.SampleTerrainHeight(cx, cz);
		h = MathF.Max(h, layout.SampleTerrainHeight(cx - span, cz - span));
		h = MathF.Max(h, layout.SampleTerrainHeight(cx + span, cz - span));
		h = MathF.Max(h, layout.SampleTerrainHeight(cx - span, cz + span));
		h = MathF.Max(h, layout.SampleTerrainHeight(cx + span, cz + span));
		return h;
	}

	/// <summary>
	/// 构建全城 4-bit 正交模块化拼路 + 斜坡防悬空路基 + 克制街道小品
	/// </summary>
	public void Build(Node3D staticWorldRoot, CityLayout layout)
	{
		_spawnedBatches.Clear();
		EnsureAssetsLoaded();

		if (HasModularRoadAssets)
			BuildModularKenneyRoads(staticWorldRoot, layout);
		else
			BuildFallbackOrthogonalRoads(staticWorldRoot, layout);

		BuildRoadsideProps(staticWorldRoot, layout);
	}

	private void BuildModularKenneyRoads(Node3D staticWorldRoot, CityLayout layout)
	{
		float tileSize = CityLayout.RoadTileSize;
		float half = tileSize * 0.5f;

		var straightList     = new List<Transform3D>(256);
		var crossingList     = new List<Transform3D>(32);
		var bendList         = new List<Transform3D>(32);
		var intersectionList = new List<Transform3D>(48);
		var crossroadList    = new List<Transform3D>(32);
		var crossroadLnList  = new List<Transform3D>(24);
		var endList          = new List<Transform3D>(16);
		var squareList       = new List<Transform3D>(8);
		var foundationList   = new List<Transform3D>(64);

		var tiles = layout.RoadTiles;
		for (int i = 0; i < tiles.Count; i++)
		{
			var t = tiles[i];
			float cx = t.CenterX;
			float cz = t.CenterZ;

			// 1. 直接基于 CityLayout.SampleDesignRoadBaseY 共享连续设计高程铺设斜坡与平台路块：
			//    前后相邻格共享同一边界高程（0.000m 误差），彻底消除高坡路口垂直错位与绿地穿模断缝！
			bool placedSlope = false;
			if (_roadStraight != null && (t.BitMask == (CityLayout.DirNorth | CityLayout.DirSouth) || t.BitMask == (CityLayout.DirEast | CityLayout.DirWest)))
			{
				bool isNS = t.BitMask == (CityLayout.DirNorth | CityLayout.DirSouth);
				float yStart, yEnd;
				Vector3 axisRun;
				if (isNS)
				{
					// 从南(+Z)指向北(-Z)
					yStart = layout.SampleDesignRoadBaseY(cx, cz + half);
					yEnd   = layout.SampleDesignRoadBaseY(cx, cz - half);
					axisRun = new Vector3(0f, yEnd - yStart, -tileSize);
				}
				else
				{
					// 从西(-X)指向东(+X)
					yStart = layout.SampleDesignRoadBaseY(cx - half, cz);
					yEnd   = layout.SampleDesignRoadBaseY(cx + half, cz);
					axisRun = new Vector3(tileSize, yEnd - yStart, 0f);
				}

				float dy = MathF.Abs(yEnd - yStart);
				if (dy >= 0.05f)
				{
					float slopeLen = axisRun.Length();
					Vector3 dirX = axisRun / slopeLen;
					Vector3 dirZ = isNS ? Vector3.Right : Vector3.Back; // 保持右手系 det(dirX, dirY, dirZ) = +1
					Vector3 dirY = dirZ.Cross(dirX).Normalized();
					float yMid = (yStart + yEnd) * 0.5f;

					// 爬坡直道改用微俯仰 road-straight.glb：使用局部三轴列向量缩放（严禁使用世界空间左乘 Basis.Scaled 导致 12 倍 Y 轴错切！），
					// 长度按 1/cos(θ) 精确补偿并增加 0.25m 端面搭接彻底消缝，厚度与平路 100% 统一！
					var slopeBasis = new Basis(
						dirX * (slopeLen + 0.25f),
						dirY * FlatTileScaleY,
						dirZ * tileSize);
					var slopeTf = new Transform3D(slopeBasis, new Vector3(cx, yMid + FlatTileBaseLift, cz));

					if (t.IsCrosswalk && _roadCrossing != null)
						crossingList.Add(slopeTf);
					else
						straightList.Add(slopeTf);

					// 取消厚重深灰混凝土侧墙，仅在路面底面保留极薄 0.22m 防漏光垫层（局部三轴缩放，无错切）
					const float fDepth = 0.22f;
					var fBasis = new Basis(
						dirX * (slopeLen + 0.16f),
						dirY * fDepth,
						dirZ * (tileSize * 0.96f));
					Vector3 fCenter = new Vector3(cx, yMid + FlatTileBaseLift, cz) - dirY * (fDepth * 0.5f + 0.01f);
					foundationList.Add(new Transform3D(fBasis, fCenter));

					placedSlope = true;
				}
			}

			if (placedSlope) continue;

			// 2. 水平路块与平台路口格：直接绑定连续设计高程 SampleDesignRoadBaseY（与两侧斜坡首尾 0.000m 完美咬合！）
			float flatBaseY = layout.SampleDesignRoadBaseY(cx, cz);

			var (kind, rotDeg) = ResolveTileMeshAndRotation(t.BitMask, t.IsCrosswalk);
			var tileBasis = Basis.FromEuler(new Vector3(0f, Mathf.DegToRad(rotDeg), 0f))
				.Scaled(new Vector3(tileSize, FlatTileScaleY, tileSize));
			var tf = new Transform3D(tileBasis, new Vector3(cx, flatBaseY + FlatTileBaseLift, cz));

			switch (kind)
			{
				case "crossroad":
					if (t.Type == RoadType.Arterial && _roadCrossroadLine != null)
						crossroadLnList.Add(tf);
					else
						crossroadList.Add(tf);
					break;
				case "intersection":
					intersectionList.Add(tf);
					break;
				case "crossing":
					if (_roadCrossing != null) crossingList.Add(tf);
					else straightList.Add(tf);
					break;
				case "bend":
					bendList.Add(tf);
					break;
				case "end":
					endList.Add(tf);
					break;
				case "square":
					squareList.Add(tf);
					break;
				default:
					straightList.Add(tf);
					break;
			}

			// 仅在山顶平台或高程过渡格底面加极薄 0.22m 防漏光垫层（宽度收进路缘内侧 0.96，侧面绝不露出厚重深灰水泥墙）
			if (flatBaseY > 0.25f)
			{
				const float thinDepth = 0.22f;
				var fBasis = Basis.Identity.Scaled(new Vector3(tileSize * 0.96f, thinDepth, tileSize * 0.96f));
				foundationList.Add(new Transform3D(fBasis, new Vector3(cx, flatBaseY + FlatTileBaseLift - thinDepth * 0.5f - 0.01f, cz)));
			}
		}

		// MultiMesh 批量提交（全城数百块模块化路砖合并为极少量 Draw Calls！）
		SpawnMeshBatch(staticWorldRoot, "Roads_Straight",      _roadStraight,     straightList);
		SpawnMeshBatch(staticWorldRoot, "Roads_Crossing",      _roadCrossing,     crossingList);
		SpawnMeshBatch(staticWorldRoot, "Roads_Bend",          _roadBend,         bendList);
		SpawnMeshBatch(staticWorldRoot, "Roads_Intersection",  _roadIntersection, intersectionList);
		SpawnMeshBatch(staticWorldRoot, "Roads_Crossroad",     _roadCrossroad,    crossroadList);
		SpawnMeshBatch(staticWorldRoot, "Roads_CrossroadLine", _roadCrossroadLine, crossroadLnList);
		SpawnMeshBatch(staticWorldRoot, "Roads_EndRound",      _roadEndRound ?? _roadEnd, endList);
		SpawnMeshBatch(staticWorldRoot, "Roads_Square",        _roadSquare ?? _roadCrossroad, squareList);

		if (foundationList.Count > 0)
		{
			var fMesh = new BoxMesh { Size = Vector3.One };
			var fMat = new StandardMaterial3D { AlbedoColor = new Color(0.50f, 0.54f, 0.52f), Roughness = 0.94f };
			SpawnMeshBatch(staticWorldRoot, "Roads_SlopeFoundations", fMesh, foundationList, fMat);
		}
	}

	/// <summary>
	/// 零资产开箱兜底：即使未放入 Kenney GLB 模型，也严格按 20m 正交格网生成零重叠的清爽沥青块
	/// </summary>
	private void BuildFallbackOrthogonalRoads(Node3D staticWorldRoot, CityLayout layout)
	{
		float tileSize = CityLayout.RoadTileSize;
		float half = tileSize * 0.5f;
		var roadTransforms = new List<Transform3D>(layout.RoadTiles.Count);
		var curbTransforms = new List<Transform3D>(layout.RoadTiles.Count);

		for (int i = 0; i < layout.RoadTiles.Count; i++)
		{
			var t = layout.RoadTiles[i];
			float baseY = SampleFlatTileBaseY(layout, t.CenterX, t.CenterZ, half);
			curbTransforms.Add(new Transform3D(
				Basis.Identity.Scaled(new Vector3(tileSize, 0.24f, tileSize)),
				new Vector3(t.CenterX, baseY + 0.12f, t.CenterZ)));
			roadTransforms.Add(new Transform3D(
				Basis.Identity.Scaled(new Vector3(tileSize * 0.80f, 0.26f, tileSize * 0.80f)),
				new Vector3(t.CenterX, baseY + 0.14f, t.CenterZ)));
		}

		SpawnMeshBatch(staticWorldRoot, "FallbackRoads_Sidewalk", new BoxMesh { Size = Vector3.One }, curbTransforms,
			new StandardMaterial3D { AlbedoColor = new Color(0.62f, 0.66f, 0.72f), Roughness = 0.86f });
		SpawnMeshBatch(staticWorldRoot, "FallbackRoads_Asphalt", new BoxMesh { Size = Vector3.One }, roadTransforms,
			new StandardMaterial3D { AlbedoColor = new Color(0.20f, 0.23f, 0.28f), Roughness = 0.90f });
	}

	/// <summary>
	/// 克制、精准、零穿模的街道小品（悬臂红绿灯、现代路灯、高速龙门架、郊区电线杆、停机坪引道锥桶）：
	/// 全部立在人行道最外缘（距路格中心 ±9.55m），100% 避让车行道（±8.0m）、行人主线（±8.9m）与建筑碰撞盒！
	/// </summary>
	private void BuildRoadsideProps(Node3D staticWorldRoot, CityLayout layout)
	{
		float tileSize = CityLayout.RoadTileSize;
		float half = tileSize * 0.5f;
		const float curbEdgeOff = 9.55f; // 站在 20m 路块最外缘（0.45m 距外沿），绝不挡行人车辆

		var trafficHangingList = new List<Transform3D>(48);
		var lightCurvedList    = new List<Transform3D>(128);
		var lightDoubleList    = new List<Transform3D>(16);
		var lightSquareList    = new List<Transform3D>(128);
		var elecPoleList       = new List<Transform3D>(64);
		var highwaySignList    = new List<Transform3D>(8);
		var warnSignList       = new List<Transform3D>(16);
		var coneList           = new List<Transform3D>(16);

		var occupied = new List<(float X, float Z)>(256);

		bool CanPlace(float x, float z, float minSpacing)
		{
			// 避开停机坪净空区与资料馆主体
			float hdx = x - layout.HelipadPoint.X;
			float hdz = z - layout.HelipadPoint.Z;
			if (hdx * hdx + hdz * hdz < 22f * 22f) return false;

			float ldx = x - layout.LibraryPoint.X;
			float ldz = z - layout.LibraryPoint.Z;
			if (ldx * ldx + ldz * ldz < 14.5f * 14.5f) return false;

			if (layout.IsInsideAnyBuilding(x, z, padding: 1.0f)) return false;

			float r2 = minSpacing * minSpacing;
			for (int i = 0; i < occupied.Count; i++)
			{
				float dx = x - occupied[i].X;
				float dz = z - occupied[i].Z;
				if (dx * dx + dz * dz < r2) return false;
			}
			return true;
		}

		var tiles = layout.RoadTiles;
		for (int i = 0; i < tiles.Count; i++)
		{
			var t = tiles[i];
			float cx = t.CenterX;
			float cz = t.CenterZ;

			// 1. 仅在城区主干道十字路口（mask == 15 && Arterial）对角人行道角点放置 2 盏精致悬臂红绿灯（克制清晰不杂乱）
			if (t.IsUrbanCore && t.Type == RoadType.Arterial && t.BitMask == 15 && _trafficLightHanging != null)
			{
				// 放在东北角(+curb, -curb)朝西伸臂、西南角(-curb, +curb)朝东伸臂，视野通透无打架
				(float ox, float oz, float ax, float az)[] corners =
				{
					( curbEdgeOff, -curbEdgeOff, -1f,  0f),
					(-curbEdgeOff,  curbEdgeOff,  1f,  0f)
				};
				for (int c = 0; c < corners.Length; c++)
				{
					float px = cx + corners[c].ox;
					float pz = cz + corners[c].oz;
					if (!CanPlace(px, pz, 8.0f)) continue;
					float py = SampleOrthogonalTileSurfaceY(layout, px, pz, onSidewalk: true);
					trafficHangingList.Add(MakeArmOrientedTransform(px, py, pz, corners[c].ax, corners[c].az, new Vector3(10.8f, 10.8f, 10.8f)));
					occupied.Add((px, pz));
				}
				continue;
			}

			// 2. 停机坪专用支路圆润尽头点缀 2 个低矮安全指引锥桶
			if (t.BitMask is 1 or 2 or 4 or 8 && _constructionCone != null)
			{
				float dHeli = MathF.Sqrt((cx - layout.HelipadPoint.X) * (cx - layout.HelipadPoint.X) + (cz - layout.HelipadPoint.Z) * (cz - layout.HelipadPoint.Z));
				if (dHeli < 60f)
				{
					float y1 = SampleOrthogonalTileSurfaceY(layout, cx + 6f, cz - 7.8f, onSidewalk: true);
					float y2 = SampleOrthogonalTileSurfaceY(layout, cx + 6f, cz + 7.8f, onSidewalk: true);
					coneList.Add(new Transform3D(Basis.Identity.Scaled(new Vector3(6.5f, 6.5f, 6.5f)), new Vector3(cx + 6f, y1, cz - 7.8f)));
					coneList.Add(new Transform3D(Basis.Identity.Scaled(new Vector3(6.5f, 6.5f, 6.5f)), new Vector3(cx + 6f, y2, cz + 7.8f)));
				}
				continue;
			}

			// 3. 仅在直道格（N|S = 5 或 E|W = 10）间隔布设路灯 / 郊区电线杆 / 关键高速龙门牌
			bool isNS = t.BitMask == (CityLayout.DirNorth | CityLayout.DirSouth);
			bool isEW = t.BitMask == (CityLayout.DirEast | CityLayout.DirWest);
			if (!isNS && !isEW) continue;

			// 跳过坡度显著的斜坡格，避免路灯在斜坡边悬浮
			float slopeDy = isNS
				? MathF.Abs(layout.SampleDesignRoadBaseY(cx, cz - half) - layout.SampleDesignRoadBaseY(cx, cz + half))
				: MathF.Abs(layout.SampleDesignRoadBaseY(cx + half, cz) - layout.SampleDesignRoadBaseY(cx - half, cz));
			if (slopeDy >= SlopeThresholdMeters) continue;

			// 3A. 北向出城主干道口 & 南城主轴入口：仅立 2 座标志性跨路高速龙门牌
			if (isNS && t.Type == RoadType.Arterial && t.GridX == 0 && (_signHighwayDetailed != null || _signHighway != null))
			{
				bool isNorthGate = t.GridZ == layout.NorthRingGridZ - 1;
				bool isSouthGate = t.GridZ == layout.SouthRingGridZ + 1;
				if ((isNorthGate || isSouthGate) && highwaySignList.Count < 4)
				{
					if (CanPlace(cx - curbEdgeOff, cz, 5f) && CanPlace(cx + curbEdgeOff, cz, 5f))
					{
						float py = SampleOrthogonalTileSurfaceY(layout, cx, cz, onSidewalk: true);
						// 龙门架两立柱沿局部 Z 轴跨度 1.0，对齐到 X 轴横跨 19.2m 稳落两侧人行道外缘，牌面朝南迎向北上车流！
						var basis = new Basis(
							new Vector3(0f, 0f, -12.5f),
							new Vector3(0f, 10.8f, 0f),
							new Vector3(19.2f, 0f, 0f));
						highwaySignList.Add(new Transform3D(basis, new Vector3(cx, py, cz)));
						occupied.Add((cx - curbEdgeOff, cz));
						occupied.Add((cx + curbEdgeOff, cz));
						continue;
					}
				}
			}

			// 3B. 克制路灯/郊区电线杆间隔：每 3 格（60m）单侧交替一盏，画面极度干净疏朗！
			int axisCoord = isNS ? t.GridZ : t.GridX;
			if (Math.Abs(axisCoord) % 3 != 1) continue;
			if (t.IsCrosswalk) continue; // 不在斑马线格抢镜

			float side = ((Math.Abs(axisCoord) / 3) % 2 == 0) ? 1f : -1f;
			float poleX = isNS ? (cx + side * curbEdgeOff) : cx;
			float poleZ = isNS ? cz : (cz + side * curbEdgeOff);
			float armX = isNS ? -side : 0f;
			float armZ = isNS ? 0f : -side;

			if (!CanPlace(poleX, poleZ, 14f)) continue;
			float pyPole = SampleOrthogonalTileSurfaceY(layout, poleX, poleZ, onSidewalk: true);

			if (t.Type == RoadType.Rural)
			{
				if (_electricityPoleSingle != null)
				{
					elecPoleList.Add(MakeArmOrientedTransform(poleX, pyPole, poleZ, armX, armZ, new Vector3(12.0f, 12.0f, 12.0f)));
					occupied.Add((poleX, poleZ));
				}
			}
			else if (t.Type == RoadType.Arterial && _lightCurved != null)
			{
				lightCurvedList.Add(MakeArmOrientedTransform(poleX, pyPole, poleZ, armX, armZ, new Vector3(9.6f, 9.6f, 9.6f)));
				occupied.Add((poleX, poleZ));
			}
			else if (_lightSquare != null || _lightCurved != null)
			{
				var list = _lightSquare != null ? lightSquareList : lightCurvedList;
				float s = _lightSquare != null ? 8.8f : 9.2f;
				list.Add(MakeArmOrientedTransform(poleX, pyPole, poleZ, armX, armZ, new Vector3(s, s, s)));
				occupied.Add((poleX, poleZ));
			}
		}

		// 4. 中央矩形公园广场四角点缀 4 盏对称双臂弧形景观灯（避开资料馆主体与道路）
		if (_lightCurvedDouble != null)
		{
			const float offset = 22.0f;
			(float ox, float oz)[] parkCorners = { (-offset, -offset), (offset, -offset), (offset, offset), (-offset, offset) };
			for (int k = 0; k < parkCorners.Length; k++)
			{
				float px = layout.CentralParkCenter.X + parkCorners[k].ox;
				float pz = layout.CentralParkCenter.Z + parkCorners[k].oz;
				if (!CanPlace(px, pz, 6f)) continue;
				float py = layout.SampleTerrainHeight(px, pz);
				lightDoubleList.Add(MakeArmOrientedTransform(px, py, pz, parkCorners[k].ox, parkCorners[k].oz, new Vector3(9.8f, 9.8f, 9.8f)));
				occupied.Add((px, pz));
			}
		}

		SpawnMeshBatch(staticWorldRoot, "RoadProps_TrafficLights", _trafficLightHanging, trafficHangingList);
		SpawnMeshBatch(staticWorldRoot, "RoadProps_CurvedLights", _lightCurved, lightCurvedList);
		SpawnMeshBatch(staticWorldRoot, "RoadProps_DoubleLights", _lightCurvedDouble, lightDoubleList);
		SpawnMeshBatch(staticWorldRoot, "RoadProps_SquareLights", _lightSquare, lightSquareList);
		SpawnMeshBatch(staticWorldRoot, "RoadProps_ElectricityPoles", _electricityPoleSingle, elecPoleList);
		SpawnMeshBatch(staticWorldRoot, "RoadProps_HighwaySigns", _signHighwayDetailed ?? _signHighway, highwaySignList);
		SpawnMeshBatch(staticWorldRoot, "RoadProps_WarnSigns", _signWarning, warnSignList);
		SpawnMeshBatch(staticWorldRoot, "RoadProps_Cones", _constructionCone, coneList);
	}

	private static Transform3D MakeArmOrientedTransform(float x, float y, float z, float armDirX, float armDirZ, Vector3 scale)
	{
		float len = MathF.Sqrt(armDirX * armDirX + armDirZ * armDirZ);
		Vector3 zAxis = len > 0.001f ? new Vector3(-armDirX / len, 0f, -armDirZ / len) : Vector3.Back;
		Vector3 yAxis = Vector3.Up;
		Vector3 xAxis = yAxis.Cross(zAxis).Normalized();
		var basis = new Basis(xAxis * scale.X, yAxis * scale.Y, zAxis * scale.Z);
		return new Transform3D(basis, new Vector3(x, y, z));
	}

	private void SpawnMeshBatch(Node3D parent, string name, Mesh? mesh, List<Transform3D> transforms, Material? materialOverride = null)
	{
		if (mesh == null || transforms.Count == 0) return;
		var mm = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = false,
			InstanceCount = transforms.Count,
			VisibleInstanceCount = transforms.Count,
			Mesh = mesh
		};
		for (int i = 0; i < transforms.Count; i++)
			mm.SetInstanceTransform(i, transforms[i]);

		var mmi = new MultiMeshInstance3D
		{
			Name = name,
			Multimesh = mm,
			MaterialOverlay = _weatherOverlayMat
		};
		if (materialOverride != null)
			mmi.MaterialOverride = materialOverride;

		parent.AddChild(mmi);
		_spawnedBatches.Add(mmi);
	}
}
