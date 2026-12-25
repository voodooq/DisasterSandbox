using System;
using System.Collections.Generic;
using Core.Simulation.Agents;
using Core.Simulation.Spatial;
using Core.Simulation.World;
using Engine.Presentation.World;
using Godot;

namespace Engine.Presentation.Crowd;

/// <summary>
/// Godot 4 (.NET) 千人拟人化群体渲染控制器：
/// 1. 优先自动从 Assets/Models/Characters/ 提取多款 Kenney Mini Characters .glb（男/女市民、工人、警员、专属僵尸），
///    所有网格均已由 GlbMeshExtractor 归零脚底至 Y=0，结合 2.6 倍精准缩放呈现真实 1.65~1.95m 身高；
/// 2. 严格沿 SimulationEngine 提供的真实行走朝向 HeadingX/Z 转向、贴合 3D 地形与人行道顶面，并自动隐藏车内乘客；
/// 3. 配套应急双肩包与医用口罩按需 MultiMesh 池。
/// </summary>
public partial class CrowdMultiMeshRenderer : Node3D
{
	[Export] public int MaxPopulation { get; set; } = 3000;
	[Export] public Shader? CrowdShader { get; set; }
	[Export] public Mesh? CustomHumanoidMesh { get; set; }
	[Export] public bool ShowTacticalRings { get; set; } = false;
	[Export] public float CharacterModelScale { get; set; } = 2.6f;
	[Export] public float CharacterYawOffsetDeg { get; set; } = 0.0f;

	// Kenney 多款式角色池（严格区分男/女模型池，搭配年龄与体型基因缩放实现清晰 3D 区分）
	private readonly List<MultiMeshInstance3D> _maleCivilianPools = new();
	private readonly List<MultiMeshInstance3D> _femaleCivilianPools = new();
	private MultiMeshInstance3D? _workerPool;
	private MultiMeshInstance3D? _policePool;
	private MultiMeshInstance3D? _zombiePool;
	private bool _useKenneyCharacters;

	// 兜底单网格 4 通道 Shader 池
	private MultiMeshInstance3D? _fallbackBodyMmi;

	// 动态配饰池
	private MultiMeshInstance3D _backpackMmi = null!;
	private MultiMeshInstance3D _maskMmi = null!;
	private MultiMeshInstance3D _ringMmi = null!;

	private float _animClock;

	public override void _Ready()
	{
		if (CustomHumanoidMesh == null && TrySetupKenneyCharacterPools())
		{
			_useKenneyCharacters = true;
		}
		else
		{
			_useKenneyCharacters = false;
			SetupFallbackBodyMultiMesh();
		}

		SetupAccessoryMultiMeshes();
	}

	private bool TrySetupKenneyCharacterPools()
	{
		string[] malePaths =
		{
			"res://Assets/Models/Characters/character-male-a.glb",
			"res://Assets/Models/Characters/character-male-b.glb",
			"res://Assets/Models/Characters/character-male-c.glb",
			"res://Assets/Models/Characters/character-male-d.glb",
			"res://Assets/Models/Characters/character-male-e.glb",
			"res://Assets/Models/Characters/character-male-f.glb"
		};

		string[] femalePaths =
		{
			"res://Assets/Models/Characters/character-female-a.glb",
			"res://Assets/Models/Characters/character-female-b.glb",
			"res://Assets/Models/Characters/character-female-c.glb",
			"res://Assets/Models/Characters/character-female-d.glb",
			"res://Assets/Models/Characters/character-female-e.glb",
			"res://Assets/Models/Characters/character-female-f.glb"
		};

		int perPoolCap = Math.Max(300, MaxPopulation / 3);
		for (int i = 0; i < malePaths.Length; i++)
		{
			var mesh = GlbMeshExtractor.ExtractMergedMesh(malePaths[i]);
			if (mesh != null)
				_maleCivilianPools.Add(CreateCharacterPool($"MaleCivChar_{i}", mesh, perPoolCap));
		}
		for (int i = 0; i < femalePaths.Length; i++)
		{
			var mesh = GlbMeshExtractor.ExtractMergedMesh(femalePaths[i]);
			if (mesh != null)
				_femaleCivilianPools.Add(CreateCharacterPool($"FemaleCivChar_{i}", mesh, perPoolCap));
		}

		if (_maleCivilianPools.Count == 0 && _femaleCivilianPools.Count == 0)
			return false;

		var workerMesh = GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/Characters/character-worker.glb");
		if (workerMesh != null)
			_workerPool = CreateCharacterPool("WorkerChar", workerMesh, perPoolCap);

		var policeMesh = GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/Characters/character-soldier.glb");
		if (policeMesh != null)
			_policePool = CreateCharacterPool("PoliceChar", policeMesh, perPoolCap);

		var zombieMesh = GlbMeshExtractor.ExtractMergedMesh("res://Assets/Models/Characters/character-zombie.glb");
		if (zombieMesh != null)
			_zombiePool = CreateCharacterPool("ZombieChar", zombieMesh, MaxPopulation);

		GD.Print($"[CrowdMultiMeshRenderer] Kenney 人物自动提取完成: 男={_maleCivilianPools.Count}款, 女={_femaleCivilianPools.Count}款, 工程={(_workerPool != null ? 1 : 0)}, 警员={(_policePool != null ? 1 : 0)}, 僵尸={(_zombiePool != null ? 1 : 0)}");
		return true;
	}

	private MultiMeshInstance3D CreateCharacterPool(string name, Mesh mesh, int capacity)
	{
		var mmi = new MultiMeshInstance3D { Name = name };
		var mm = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = false,
			UseCustomData = false,
			InstanceCount = capacity,
			VisibleInstanceCount = 0,
			Mesh = mesh
		};
		mmi.Multimesh = mm;
		AddChild(mmi);
		return mmi;
	}

	private void SetupFallbackBodyMultiMesh()
	{
		_fallbackBodyMmi = new MultiMeshInstance3D { Name = "HumanoidBodies" };
		var mm = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = false,
			UseCustomData = true,
			InstanceCount = MaxPopulation,
			VisibleInstanceCount = 0,
			Mesh = CustomHumanoidMesh ?? BuildProceduralMaskedHumanoid()
		};

		if (CrowdShader != null)
		{
			var mat = new ShaderMaterial { Shader = CrowdShader };
			_fallbackBodyMmi.MaterialOverride = mat;
		}

		_fallbackBodyMmi.Multimesh = mm;
		AddChild(_fallbackBodyMmi);
	}

	private void SetupAccessoryMultiMeshes()
	{
		_backpackMmi = CreateSimpleAccessoryPool(
			"Backpacks",
			new BoxMesh { Size = new Vector3(0.34f, 0.42f, 0.22f) },
			new Color(0.82f, 0.46f, 0.18f));

		_maskMmi = CreateSimpleAccessoryPool(
			"FaceMasks",
			new BoxMesh { Size = new Vector3(0.24f, 0.12f, 0.08f) },
			new Color(0.92f, 0.97f, 1.0f));

		var ringMesh = new TorusMesh { InnerRadius = 0.42f, OuterRadius = 0.56f, Rings = 12, RingSegments = 6 };
		_ringMmi = CreateSimpleAccessoryPool("StatusRings", ringMesh, new Color(0.22f, 0.74f, 0.97f));
		_ringMmi.Visible = ShowTacticalRings;
	}

	private MultiMeshInstance3D CreateSimpleAccessoryPool(string name, Mesh mesh, Color albedo)
	{
		var mmi = new MultiMeshInstance3D { Name = name };
		var mat = new StandardMaterial3D { AlbedoColor = albedo, Roughness = 0.7f };
		var mm = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = false,
			UseCustomData = false,
			InstanceCount = MaxPopulation,
			VisibleInstanceCount = 0,
			Mesh = mesh
		};
		mmi.MaterialOverride = mat;
		mmi.Multimesh = mm;
		AddChild(mmi);
		return mmi;
	}

	/// <summary>
	/// 每帧从纯 C# 的 Core.Simulation 同步千人快照到 GPU MultiMesh（支持 3D 地形贴地与人行道高度对齐）
	/// </summary>
	public void SyncFromSimulation(
		IReadOnlyList<NPCAgent> agents,
		IReadOnlyList<AppearanceGene> genes,
		float deltaSec,
		CityLayout? layout = null,
		NavigationGrid? navGrid = null)
	{
		_animClock += deltaSec;

		if (_useKenneyCharacters)
			SyncKenneyCharacters(agents, genes, layout, navGrid);
		else
			SyncFallbackCharacters(agents, genes, layout, navGrid);
	}

	private void SyncKenneyCharacters(IReadOnlyList<NPCAgent> agents, IReadOnlyList<AppearanceGene> genes, CityLayout? layout, NavigationGrid? navGrid)
	{
		int count = Math.Min(agents.Count, MaxPopulation);
		int[] maleCounters = new int[_maleCivilianPools.Count];
		int[] femaleCounters = new int[_femaleCivilianPools.Count];
		int workerIdx = 0, policeIdx = 0, zombieIdx = 0;
		int bagIdx = 0, maskIdx = 0, ringIdx = 0;

		var bagMm = _backpackMmi.Multimesh;
		var maskMm = _maskMmi.Multimesh;
		var ringMm = _ringMmi.Multimesh;
		float yawOffsetRad = Mathf.DegToRad(CharacterYawOffsetDeg);

		for (int i = 0; i < count; i++)
		{
			var npc = agents[i];
			// 乘车、已登机待飞或已乘机离城的 NPC 均从地面步行渲染隐藏，避免穿模与起飞后滞留地面闪烁
			if (npc.IsAlive && (npc.VehicleId != null || npc.ShelteredInId.HasValue || npc.IsBoardedEvacAircraft || npc.HasEscapedRegion)) continue;

			var gene = genes[i];
			float yaw = Mathf.Atan2(npc.HeadingX, npc.HeadingZ) + yawOffsetRad;
			float curSpeed = MathF.Sqrt(npc.VelX * npc.VelX + npc.VelZ * npc.VelZ);
			float speedFreq = npc.CurrentAction switch
			{
				ActionType.FleeDanger => 13f,
				ActionType.Evacuate   => 9f,
				ActionType.Dead       => 0f,
				_                     => 5.5f
			};

			// 仅在实际行进（速度 > 0.25 m/s）时播放步态起伏，驻足或微停时保持稳态绝不原地抽动
			bool moving = (npc.IsAlive && curSpeed > 0.25f) || npc.IsZombie;
			float phase = moving ? (_animClock * speedFreq + npc.Id * 0.73f) : 0f;
			float bobY = moving ? MathF.Abs(MathF.Sin(phase)) * 0.08f : 0f;
			float swayZ = moving ? MathF.Sin(phase) * 0.05f : 0f;

			float pitchX = (!npc.IsAlive && !npc.IsZombie) ? Mathf.Pi * 0.5f : 0f;
			float sW = gene.WidthScale * CharacterModelScale;
			float sH = gene.HeightScale * CharacterModelScale;

			float footY = WorldAndTrafficRenderer.SampleNpcFootY(npc, layout, navGrid);
			var basis = Basis.FromEuler(new Vector3(pitchX, yaw, swayZ)).Scaled(new Vector3(sW, sH, sW));
			var pos = new Vector3(npc.X, (npc.IsAlive || npc.IsZombie) ? footY + bobY : footY + 0.18f, npc.Z);
			var xform = new Transform3D(basis, pos);

			// 按状态、性别与职业精准路由到对应的 Kenney 角色 MultiMesh 池（避免女性或少年错配男性胡子外观）
			if (npc.IsZombie && _zombiePool != null)
			{
				var mm = _zombiePool.Multimesh;
				if (zombieIdx < mm.InstanceCount)
					mm.SetInstanceTransform(zombieIdx++, xform);
			}
			else if (npc.Role == AgentRole.Engineer && npc.Gender == NpcGender.Male && _workerPool != null)
			{
				var mm = _workerPool.Multimesh;
				if (workerIdx < mm.InstanceCount)
					mm.SetInstanceTransform(workerIdx++, xform);
			}
			else if (npc.Role == AgentRole.Police && npc.Gender == NpcGender.Male && _policePool != null)
			{
				var mm = _policePool.Multimesh;
				if (policeIdx < mm.InstanceCount)
					mm.SetInstanceTransform(policeIdx++, xform);
			}
			else if (npc.Gender == NpcGender.Female && _femaleCivilianPools.Count > 0)
			{
				int poolId = Math.Abs(npc.Id) % _femaleCivilianPools.Count;
				var mm = _femaleCivilianPools[poolId].Multimesh;
				if (femaleCounters[poolId] < mm.InstanceCount)
					mm.SetInstanceTransform(femaleCounters[poolId]++, xform);
			}
			else if (_maleCivilianPools.Count > 0)
			{
				int poolId = Math.Abs(npc.Id) % _maleCivilianPools.Count;
				var mm = _maleCivilianPools[poolId].Multimesh;
				if (maleCounters[poolId] < mm.InstanceCount)
					mm.SetInstanceTransform(maleCounters[poolId]++, xform);
			}
			else if (_femaleCivilianPools.Count > 0)
			{
				int poolId = Math.Abs(npc.Id) % _femaleCivilianPools.Count;
				var mm = _femaleCivilianPools[poolId].Multimesh;
				if (femaleCounters[poolId] < mm.InstanceCount)
					mm.SetInstanceTransform(femaleCounters[poolId]++, xform);
			}

			if (!npc.IsAlive) continue;

			// 动态配饰按真实人物比例跟随角色
			var accBasis = Basis.FromEuler(new Vector3(0f, yaw, 0f)).Scaled(new Vector3(gene.WidthScale * 1.15f, gene.HeightScale * 1.15f, gene.WidthScale * 1.15f));

			bool hasBag = npc.CurrentAction is ActionType.HoardSupplies or ActionType.Evacuate or ActionType.FleeDanger
						  || (gene.Accessories & AccessoryFlags.Backpack) != 0;
			if (hasBag && bagIdx < MaxPopulation)
			{
				var bagOffset = Basis.FromEuler(new Vector3(0f, yaw, 0f)) * new Vector3(0f, 0.92f * gene.HeightScale, -0.32f);
				bagMm.SetInstanceTransform(bagIdx++, new Transform3D(accBasis, pos + bagOffset));
			}

			bool hasMask = npc.DisasterConfidence > 0.55f || (gene.Accessories & AccessoryFlags.FaceMask) != 0;
			if (hasMask && maskIdx < MaxPopulation)
			{
				var maskOffset = Basis.FromEuler(new Vector3(0f, yaw, 0f)) * new Vector3(0f, 1.38f * gene.HeightScale, 0.26f);
				maskMm.SetInstanceTransform(maskIdx++, new Transform3D(accBasis, pos + maskOffset));
			}

			if (ShowTacticalRings && ringIdx < MaxPopulation)
			{
				ringMm.SetInstanceTransform(ringIdx++, new Transform3D(Basis.Identity, new Vector3(npc.X, footY + 0.08f, npc.Z)));
			}
		}

		for (int p = 0; p < _maleCivilianPools.Count; p++)
			_maleCivilianPools[p].Multimesh.VisibleInstanceCount = maleCounters[p];
		for (int p = 0; p < _femaleCivilianPools.Count; p++)
			_femaleCivilianPools[p].Multimesh.VisibleInstanceCount = femaleCounters[p];
		if (_workerPool != null) _workerPool.Multimesh.VisibleInstanceCount = workerIdx;
		if (_policePool != null) _policePool.Multimesh.VisibleInstanceCount = policeIdx;
		if (_zombiePool != null) _zombiePool.Multimesh.VisibleInstanceCount = zombieIdx;

		bagMm.VisibleInstanceCount = bagIdx;
		maskMm.VisibleInstanceCount = maskIdx;
		ringMm.VisibleInstanceCount = ringIdx;
		_ringMmi.Visible = ShowTacticalRings;
	}

	private void SyncFallbackCharacters(IReadOnlyList<NPCAgent> agents, IReadOnlyList<AppearanceGene> genes, CityLayout? layout, NavigationGrid? navGrid)
	{
		if (_fallbackBodyMmi == null) return;

		int count = Math.Min(agents.Count, MaxPopulation);
		var bodyMm = _fallbackBodyMmi.Multimesh;
		var bagMm = _backpackMmi.Multimesh;
		var maskMm = _maskMmi.Multimesh;
		var ringMm = _ringMmi.Multimesh;

		int bodyIdx = 0, bagIdx = 0, maskIdx = 0, ringIdx = 0;

		for (int i = 0; i < count; i++)
		{
			var npc = agents[i];
			if (npc.IsAlive && (npc.VehicleId != null || npc.ShelteredInId.HasValue || npc.IsBoardedEvacAircraft || npc.HasEscapedRegion)) continue;

			var gene = genes[i];
			float footY = WorldAndTrafficRenderer.SampleNpcFootY(npc, layout, navGrid);
			float yaw = Mathf.Atan2(npc.HeadingX, npc.HeadingZ);
			var basis = Basis.FromEuler(new Vector3(npc.IsAlive ? 0f : Mathf.Pi * 0.5f, yaw, 0f));
			basis = basis.Scaled(new Vector3(gene.WidthScale, gene.HeightScale, gene.WidthScale));

			var pos = new Vector3(npc.X, npc.IsAlive ? footY : footY + 0.22f, npc.Z);
			bodyMm.SetInstanceTransform(bodyIdx, new Transform3D(basis, pos));

			float zombieFrac = npc.IsZombie ? 0.95f : (npc.IsBitten ? 0.45f : 0.0f);
			float packedX = gene.SkinToneIndex + zombieFrac;
			float packedY = gene.TopColorIndex;
			float packedZ = gene.HairColorIndex * 16f + gene.BottomColorIndex;

			float speedFreq = npc.CurrentAction switch
			{
				ActionType.FleeDanger => 13f,
				ActionType.Evacuate   => 9f,
				ActionType.Dead       => 0f,
				_                     => 5.5f
			};
			float animPhase = npc.IsAlive && speedFreq > 0f ? (_animClock * speedFreq + npc.Id * 0.73f) : 0f;

			bodyMm.SetInstanceCustomData(bodyIdx++, new Color(packedX, packedY, packedZ, animPhase));

			if (!npc.IsAlive) continue;

			bool hasBag = npc.CurrentAction is ActionType.HoardSupplies or ActionType.Evacuate or ActionType.FleeDanger
						  || (gene.Accessories & AccessoryFlags.Backpack) != 0;
			if (hasBag && bagIdx < MaxPopulation)
			{
				var bagOffset = basis * new Vector3(0f, 1.05f, -0.26f);
				bagMm.SetInstanceTransform(bagIdx++, new Transform3D(basis, pos + bagOffset));
			}

			bool hasMask = npc.DisasterConfidence > 0.55f || (gene.Accessories & AccessoryFlags.FaceMask) != 0;
			if (hasMask && maskIdx < MaxPopulation)
			{
				var maskOffset = basis * new Vector3(0f, 1.48f, 0.20f);
				maskMm.SetInstanceTransform(maskIdx++, new Transform3D(basis, pos + maskOffset));
			}

			if (ShowTacticalRings && ringIdx < MaxPopulation)
			{
				ringMm.SetInstanceTransform(ringIdx++, new Transform3D(Basis.Identity, new Vector3(npc.X, footY + 0.06f, npc.Z)));
			}
		}

		bodyMm.VisibleInstanceCount = bodyIdx;
		bagMm.VisibleInstanceCount = bagIdx;
		maskMm.VisibleInstanceCount = maskIdx;
		ringMm.VisibleInstanceCount = ringIdx;
		_ringMmi.Visible = ShowTacticalRings;
	}

	private static ArrayMesh BuildProceduralMaskedHumanoid()
	{
		var st = new SurfaceTool();
		st.Begin(Mesh.PrimitiveType.Triangles);

		var skinMask   = new Color(1, 0, 0, 0);
		var topMask    = new Color(0, 1, 0, 0);
		var bottomMask = new Color(0, 0, 1, 0);
		var hairMask   = new Color(0, 0, 0, 1);

		AppendBox(st, new Vector3(-0.12f, 0.38f, 0f), new Vector3(0.16f, 0.68f, 0.18f), bottomMask);
		AppendBox(st, new Vector3( 0.12f, 0.38f, 0f), new Vector3(0.16f, 0.68f, 0.18f), bottomMask);
		AppendBox(st, new Vector3(-0.12f, 0.05f, 0.04f), new Vector3(0.17f, 0.10f, 0.24f), hairMask);
		AppendBox(st, new Vector3( 0.12f, 0.05f, 0.04f), new Vector3(0.17f, 0.10f, 0.24f), hairMask);
		AppendBox(st, new Vector3(0f, 1.02f, 0f), new Vector3(0.42f, 0.60f, 0.24f), topMask);
		AppendBox(st, new Vector3(-0.29f, 1.00f, 0f), new Vector3(0.13f, 0.50f, 0.15f), topMask);
		AppendBox(st, new Vector3( 0.29f, 1.00f, 0f), new Vector3(0.13f, 0.50f, 0.15f), topMask);
		AppendBox(st, new Vector3(-0.29f, 0.70f, 0f), new Vector3(0.11f, 0.12f, 0.12f), skinMask);
		AppendBox(st, new Vector3( 0.29f, 0.70f, 0f), new Vector3(0.11f, 0.12f, 0.12f), skinMask);
		AppendBox(st, new Vector3(0f, 1.50f, 0f), new Vector3(0.32f, 0.34f, 0.32f), skinMask);
		AppendBox(st, new Vector3(0f, 1.68f, -0.02f), new Vector3(0.35f, 0.11f, 0.36f), hairMask);
		AppendBox(st, new Vector3(0f, 1.54f, -0.16f), new Vector3(0.34f, 0.24f, 0.08f), hairMask);

		st.GenerateNormals();
		return st.Commit();
	}

	private static void AppendBox(SurfaceTool st, Vector3 center, Vector3 size, Color vertexColor)
	{
		Vector3 h = size * 0.5f;
		Vector3[] v =
		{
			center + new Vector3(-h.X, -h.Y,  h.Z),
			center + new Vector3( h.X, -h.Y,  h.Z),
			center + new Vector3( h.X,  h.Y,  h.Z),
			center + new Vector3(-h.X,  h.Y,  h.Z),
			center + new Vector3(-h.X, -h.Y, -h.Z),
			center + new Vector3( h.X, -h.Y, -h.Z),
			center + new Vector3( h.X,  h.Y, -h.Z),
			center + new Vector3(-h.X,  h.Y, -h.Z)
		};

		int[][] faces =
		{
			new[] { 0, 1, 2, 0, 2, 3 },
			new[] { 5, 4, 7, 5, 7, 6 },
			new[] { 4, 0, 3, 4, 3, 7 },
			new[] { 1, 5, 6, 1, 6, 2 },
			new[] { 3, 2, 6, 3, 6, 7 },
			new[] { 4, 5, 1, 4, 1, 0 }
		};

		st.SetColor(vertexColor);
		foreach (var f in faces)
		{
			for (int i = 0; i < 6; i++)
				st.AddVertex(v[f[i]]);
		}
	}
}
