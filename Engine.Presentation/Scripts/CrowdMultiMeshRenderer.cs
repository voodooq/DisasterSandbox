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
	[Export] public bool CloudCpuLiteMode { get; set; } = false;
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

	// 动态配饰池（背包、口罩、轻量手持作业块、任务演出脉冲细环、战术环）
	private MultiMeshInstance3D _backpackMmi = null!;
	private MultiMeshInstance3D _maskMmi = null!;
	private MultiMeshInstance3D _toolPropMmi = null!;
	private MultiMeshInstance3D _taskWorkRingMmi = null!;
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

		// P1 轻量手持作业块池：持有 EquippedTool 或处于 Working 劳作态时渲染在右手前方，按功能主色区分
		var toolMmi = new MultiMeshInstance3D { Name = "ToolProps", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
		var toolMat = new StandardMaterial3D
		{
			VertexColorUseAsAlbedo = true,
			Roughness = 0.55f
		};
		var toolMm = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = true,
			UseCustomData = false,
			InstanceCount = MaxPopulation,
			VisibleInstanceCount = 0,
			Mesh = new BoxMesh { Size = new Vector3(0.24f, 0.24f, 0.44f) }
		};
		toolMmi.MaterialOverride = toolMat;
		toolMmi.Multimesh = toolMm;
		AddChild(toolMmi);
		_toolPropMmi = toolMmi;

		// 现场任务执行演出细环池（仅对正在执行 Working 演出的市民显现，关闭雾效，按任务类别呈柔青/天蓝/暖琥珀/翠绿脉冲，与取消的红圈严格区隔）
		var taskRingMmi = new MultiMeshInstance3D { Name = "TaskWorkRings", CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
		var taskRingMat = new StandardMaterial3D
		{
			VertexColorUseAsAlbedo = true,
			Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			DisableFog = true
		};
		var taskRingMm = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = true,
			UseCustomData = false,
			InstanceCount = MaxPopulation,
			VisibleInstanceCount = 0,
			Mesh = new TorusMesh { InnerRadius = 0.78f, OuterRadius = 0.98f, Rings = 20, RingSegments = 6 }
		};
		taskRingMmi.MaterialOverride = taskRingMat;
		taskRingMmi.Multimesh = taskRingMm;
		AddChild(taskRingMmi);
		_taskWorkRingMmi = taskRingMmi;

		var ringMesh = new TorusMesh { InnerRadius = 0.42f, OuterRadius = 0.56f, Rings = 12, RingSegments = 6 };
		_ringMmi = CreateSimpleAccessoryPool("StatusRings", ringMesh, new Color(0.22f, 0.74f, 0.97f));
		_ringMmi.Visible = ShowTacticalRings;
		if (CloudCpuLiteMode)
			ApplyCloudCpuLiteMode();
	}

	/// <summary>
	/// --cloud-cpu-lite 纯 CPU 轻量渲染模式：关闭全部角色与配饰阴影投射以大幅降低软光栅 CPU 占用
	/// </summary>
	public void ApplyCloudCpuLiteMode()
	{
		CloudCpuLiteMode = true;
		var off = GeometryInstance3D.ShadowCastingSetting.Off;
		foreach (var p in _maleCivilianPools) p.CastShadow = off;
		foreach (var p in _femaleCivilianPools) p.CastShadow = off;
		if (_workerPool != null) _workerPool.CastShadow = off;
		if (_policePool != null) _policePool.CastShadow = off;
		if (_zombiePool != null) _zombiePool.CastShadow = off;
		if (_fallbackBodyMmi != null) _fallbackBodyMmi.CastShadow = off;
		if (_backpackMmi != null) _backpackMmi.CastShadow = off;
		if (_maskMmi != null) _maskMmi.CastShadow = off;
		if (_toolPropMmi != null) _toolPropMmi.CastShadow = off;
		if (_taskWorkRingMmi != null) _taskWorkRingMmi.CastShadow = off;
		if (_ringMmi != null) _ringMmi.CastShadow = off;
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

	// 20Hz 物理步 → 60/120/144Hz 满帧率丝滑步行视觉插值快照（零 GC、零影响物理判定）
	private const int MaxInterpAgents = 4096;
	private readonly float[] _prevNpcX = new float[MaxInterpAgents];
	private readonly float[] _prevNpcZ = new float[MaxInterpAgents];
	private readonly bool[] _prevNpcInit = new bool[MaxInterpAgents];

	public void ResetVisualInterpolation()
	{
		Array.Clear(_prevNpcInit, 0, _prevNpcInit.Length);
	}

	public void CapturePrevVisualSnapshot(IReadOnlyList<NPCAgent> agents)
	{
		int count = Math.Min(agents.Count, MaxPopulation);
		for (int i = 0; i < count; i++)
		{
			var a = agents[i];
			if ((uint)a.Id >= MaxInterpAgents) continue;
			_prevNpcX[a.Id] = a.X;
			_prevNpcZ[a.Id] = a.Z;
			_prevNpcInit[a.Id] = true;
		}
	}

	private (float X, float Z) GetInterpolatedPos(NPCAgent npc, float alpha)
	{
		if ((uint)npc.Id < MaxInterpAgents && _prevNpcInit[npc.Id])
		{
			float dx = npc.X - _prevNpcX[npc.Id];
			float dz = npc.Z - _prevNpcZ[npc.Id];
			if (dx * dx + dz * dz < 144f)
				return (_prevNpcX[npc.Id] + dx * alpha, _prevNpcZ[npc.Id] + dz * alpha);
		}
		return (npc.X, npc.Z);
	}

	/// <summary>
	/// 每帧从纯 C# 的 Core.Simulation 同步千人快照到 GPU MultiMesh（支持 3D 地形贴地、人行道高度对齐与高刷视觉插值）
	/// </summary>
	public void SyncFromSimulation(
		IReadOnlyList<NPCAgent> agents,
		IReadOnlyList<AppearanceGene> genes,
		float deltaSec,
		CityLayout? layout = null,
		NavigationGrid? navGrid = null,
		float renderAlpha = 1f)
	{
		_animClock += deltaSec;
		float alpha = Math.Clamp(renderAlpha, 0f, 1f);

		if (_useKenneyCharacters)
			SyncKenneyCharacters(agents, genes, layout, navGrid, alpha);
		else
			SyncFallbackCharacters(agents, genes, layout, navGrid, alpha);
	}

	private void SyncKenneyCharacters(IReadOnlyList<NPCAgent> agents, IReadOnlyList<AppearanceGene> genes, CityLayout? layout, NavigationGrid? navGrid, float renderAlpha)
	{
		int count = Math.Min(agents.Count, MaxPopulation);
		int[] maleCounters = new int[_maleCivilianPools.Count];
		int[] femaleCounters = new int[_femaleCivilianPools.Count];
		int workerIdx = 0, policeIdx = 0, zombieIdx = 0;
		int bagIdx = 0, maskIdx = 0, toolIdx = 0, taskRingIdx = 0, ringIdx = 0;

		var bagMm = _backpackMmi.Multimesh;
		var maskMm = _maskMmi.Multimesh;
		var toolMm = _toolPropMmi.Multimesh;
		var taskRingMm = _taskWorkRingMmi.Multimesh;
		var ringMm = _ringMmi.Multimesh;
		float yawOffsetRad = Mathf.DegToRad(CharacterYawOffsetDeg);

		for (int i = 0; i < count; i++)
		{
			var npc = agents[i];
			// 乘车、已登机待飞或已乘机离城的 NPC 均从地面步行渲染隐藏，避免穿模与起飞后滞留地面闪烁
			if (npc.IsAlive && (npc.VehicleId != null || npc.ShelteredInId.HasValue || npc.IsBoardedEvacAircraft || npc.HasEscapedRegion)) continue;

			var gene = genes[i];
			// P1 视觉与逻辑严格分离：高刷插值后再叠加 VisualOffset，绝不影响物理距离判定！
			var (ix, iz) = GetInterpolatedPos(npc, renderAlpha);
			float drawX = ix + (npc.IsAlive ? npc.VisualOffsetX : 0f);
			float drawZ = iz + (npc.IsAlive ? npc.VisualOffsetZ : 0f);
			float hx = (npc.IsAlive && npc.HasVisualHeadingOverride) ? npc.VisualHeadingX : npc.HeadingX;
			float hz = (npc.IsAlive && npc.HasVisualHeadingOverride) ? npc.VisualHeadingZ : npc.HeadingZ;
			float yaw = Mathf.Atan2(hx, hz) + yawOffsetRad;

			float curSpeed = MathF.Sqrt(npc.VelX * npc.VelX + npc.VelZ * npc.VelZ);
			float speedFreq = npc.CurrentAction switch
			{
				ActionType.FleeDanger => 13f,
				ActionType.Evacuate   => 9f,
				ActionType.Dead       => 0f,
				_                     => 5.5f
			};

			// 行进时步态起伏；驻足时按 VisualPose 叠加程序化劳作俯仰、聚谈点头与警觉环视微动作！
			bool moving = (npc.IsAlive && curSpeed > 0.25f) || npc.IsZombie;
			float bobY = 0f;
			float swayZ = 0f;
			float pitchX = (!npc.IsAlive && !npc.IsZombie) ? Mathf.Pi * 0.5f : 0f;

			if (moving && npc.VisualPose is not (NpcVisualPose.Cheering or NpcVisualPose.Celebrating))
			{
				float phase = _animClock * speedFreq + npc.Id * 0.73f;
				bobY = MathF.Abs(MathF.Sin(phase)) * 0.08f;
				swayZ = MathF.Sin(phase) * 0.05f;
			}
			else if (npc.IsAlive)
			{
				float idleT = _animClock + npc.Id * 0.91f;
				switch (npc.VisualPose)
				{
					case NpcVisualPose.Cheering:
						// 线索突破全城欢呼：欢快蹦跳 + 左右摇臂 + 仰头挥舞
						bobY = MathF.Abs(MathF.Sin(idleT * 7.2f)) * 0.48f;
						swayZ = MathF.Sin(idleT * 5.0f) * 0.18f;
						pitchX = -0.18f + MathF.Sin(idleT * 7.2f) * 0.14f;
						yaw += MathF.Sin(idleT * 3.1f) * 0.45f;
						break;
					case NpcVisualPose.Celebrating:
						// 全线破局盛大欢庆：更高频高跳 + 喜悦转身舞动 + 激情挥舞庆典光棒
						bobY = MathF.Abs(MathF.Sin(idleT * 8.6f)) * 0.78f;
						swayZ = MathF.Sin(idleT * 6.2f) * 0.24f;
						pitchX = -0.24f + MathF.Sin(idleT * 8.6f) * 0.18f;
						yaw += MathF.Sin(idleT * 2.8f) * 1.15f;
						break;
					case NpcVisualPose.Working:
						// 强化任务现场演出幅度：明显前倾操作 + 双节拍俯仰起伏 + 左右扫探，在 52m~140m 长焦镜头下一眼可辨
						pitchX = 0.28f + MathF.Sin(idleT * 4.4f) * 0.22f;
						bobY = MathF.Abs(MathF.Sin(idleT * 4.4f)) * 0.08f;
						swayZ = MathF.Sin(idleT * 2.2f) * 0.09f;
						yaw += MathF.Sin(idleT * 1.9f) * 0.24f;
						break;
					case NpcVisualPose.Chatting:
						pitchX = MathF.Max(0f, MathF.Sin(idleT * 2.6f)) * 0.08f;
						swayZ = MathF.Sin(idleT * 1.4f) * 0.025f;
						break;
					case NpcVisualPose.AlertScan:
						yaw += MathF.Sin(idleT * 1.15f) * 0.42f;
						break;
				}
			}

			float sW = gene.WidthScale * CharacterModelScale;
			float sH = gene.HeightScale * CharacterModelScale;

			float footY = WorldAndTrafficRenderer.SampleNpcFootY(npc, layout, navGrid);
			var basis = Basis.FromEuler(new Vector3(pitchX, yaw, swayZ)).Scaled(new Vector3(sW, sH, sW));
			var pos = new Vector3(drawX, (npc.IsAlive || npc.IsZombie) ? footY + bobY : footY + 0.18f, drawZ);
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

			// 轻量手持作业块：持装备、Working 劳作态或欢呼/大捷庆典时举起挥舞荧光庆典棒！
			bool cheeringNow = npc.VisualPose is NpcVisualPose.Cheering or NpcVisualPose.Celebrating;
			if ((npc.EquippedTool != null || npc.VisualPose == NpcVisualPose.Working || cheeringNow) && toolIdx < MaxPopulation)
			{
				bool workingNow = npc.VisualPose == NpcVisualPose.Working;
				bool grandNow = npc.VisualPose == NpcVisualPose.Celebrating;
				float handBob = cheeringNow
					? (0.62f + MathF.Sin(_animClock * (grandNow ? 10.5f : 8.0f) + npc.Id) * 0.26f)
					: (workingNow ? MathF.Sin(_animClock * 7.2f + npc.Id) * 0.18f : 0f);
				float propScale = grandNow ? 1.85f : (cheeringNow ? 1.65f : (workingNow ? 1.55f : 1.15f));
				var toolRot = Basis.FromEuler(new Vector3(
					cheeringNow ? -0.95f : (pitchX * 1.0f + handBob * 2.8f),
					yaw + ((workingNow || cheeringNow) ? MathF.Sin(_animClock * (cheeringNow ? 6.4f : 3.6f) + npc.Id) * 0.35f : 0f),
					cheeringNow ? MathF.Sin(_animClock * 7.5f + npc.Id) * 0.45f : 0f));
				var handOffset = Basis.FromEuler(new Vector3(0f, yaw, 0f)) * new Vector3(0.46f * gene.WidthScale, (1.02f + handBob) * gene.HeightScale, (cheeringNow ? 0.25f : 0.48f) * gene.WidthScale);
				toolMm.SetInstanceTransform(toolIdx, new Transform3D(toolRot.Scaled(new Vector3(gene.WidthScale * propScale, gene.HeightScale * propScale, gene.WidthScale * propScale)), pos + handOffset));
				toolMm.SetInstanceColor(toolIdx, cheeringNow ? ResolveCelebrationColor(npc.Id, grandNow) : ResolveTaskOrToolColor(npc.ActiveTaskKind, npc.EquippedTool));
				toolIdx++;
			}

			// 仅正在执行现场任务演出或欢呼/大捷欢庆的市民渲染柔和脉冲细环（非红圈！）
			if ((npc.VisualPose == NpcVisualPose.Working || cheeringNow) && taskRingIdx < MaxPopulation)
			{
				bool grandNow = npc.VisualPose == NpcVisualPose.Celebrating;
				float freq = grandNow ? 6.0f : (cheeringNow ? 4.8f : 3.8f);
				float pulse = (grandNow ? 1.45f : 1.0f) + MathF.Sin(_animClock * freq + npc.Id * 0.9f) * (grandNow ? 0.32f : 0.16f);
				var ringBasis = Basis.Identity.Scaled(new Vector3(pulse * 1.55f, 1.0f, pulse * 1.55f));
				taskRingMm.SetInstanceTransform(taskRingIdx, new Transform3D(ringBasis, new Vector3(drawX, footY + 0.11f, drawZ)));
				Color tc = cheeringNow ? ResolveCelebrationColor(npc.Id, grandNow) : ResolveTaskRingColor(npc.ActiveTaskKind);
				tc.A = (grandNow ? 0.86f : 0.72f) + MathF.Sin(_animClock * freq + npc.Id * 0.9f) * 0.14f;
				taskRingMm.SetInstanceColor(taskRingIdx, tc);
				taskRingIdx++;
			}

			if (ShowTacticalRings && ringIdx < MaxPopulation)
			{
				ringMm.SetInstanceTransform(ringIdx++, new Transform3D(Basis.Identity, new Vector3(drawX, footY + 0.08f, drawZ)));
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
		toolMm.VisibleInstanceCount = toolIdx;
		taskRingMm.VisibleInstanceCount = taskRingIdx;
		ringMm.VisibleInstanceCount = ringIdx;
		_ringMmi.Visible = ShowTacticalRings;
	}

	private static Color ResolveTaskOrToolColor(NpcTaskKind taskKind, CraftedTool? tool)
	{
		if (taskKind != NpcTaskKind.None)
		{
			return taskKind switch
			{
				NpcTaskKind.Medical  => new Color(0.22f, 0.90f, 0.80f),
				NpcTaskKind.Research => new Color(0.32f, 0.78f, 1.00f),
				NpcTaskKind.Repair   => new Color(1.00f, 0.76f, 0.22f),
				NpcTaskKind.Supply   => new Color(0.32f, 0.88f, 0.46f),
				NpcTaskKind.Command  => new Color(1.00f, 0.88f, 0.34f),
				NpcTaskKind.Rescue   => new Color(1.00f, 0.54f, 0.22f),
				_                    => ResolveToolPropColor(tool)
			};
		}
		return ResolveToolPropColor(tool);
	}

	private static Color ResolveCelebrationColor(int npcId, bool isGrand)
	{
		if (!isGrand)
			return (Math.Abs(npcId) & 1) == 0 ? new Color(0.28f, 0.90f, 1.0f) : new Color(1.0f, 0.84f, 0.28f);
		return (Math.Abs(npcId) % 4) switch
		{
			0 => new Color(1.0f, 0.86f, 0.24f), // 璀璨金
			1 => new Color(0.26f, 0.94f, 0.68f), // 翡翠青
			2 => new Color(0.32f, 0.82f, 1.00f), // 天穹蓝
			_ => new Color(1.00f, 0.58f, 0.42f)  // 暖霞珊瑚
		};
	}

	private static Color ResolveTaskRingColor(NpcTaskKind taskKind) => taskKind switch
	{
		NpcTaskKind.Medical  => new Color(0.22f, 0.90f, 0.80f, 0.78f),
		NpcTaskKind.Research => new Color(0.32f, 0.78f, 1.00f, 0.78f),
		NpcTaskKind.Repair   => new Color(1.00f, 0.76f, 0.22f, 0.82f),
		NpcTaskKind.Supply   => new Color(0.32f, 0.88f, 0.46f, 0.78f),
		NpcTaskKind.Command  => new Color(1.00f, 0.88f, 0.34f, 0.85f),
		NpcTaskKind.Rescue   => new Color(1.00f, 0.54f, 0.22f, 0.82f),
		_                    => new Color(0.95f, 0.78f, 0.24f, 0.72f)
	};

	private static Color ResolveToolPropColor(CraftedTool? tool)
	{
		if (tool == null) return new Color(0.95f, 0.78f, 0.24f); // 常规劳作工具：亮工程黄
		if (tool.MedicalProtection >= tool.FireSuppression && tool.MedicalProtection >= tool.CombatPower && tool.MedicalProtection >= tool.BlastShielding && tool.MedicalProtection > 0.2f)
			return new Color(0.24f, 0.88f, 0.82f); // 医疗防毒：青色
		if (tool.FireSuppression >= tool.CombatPower && tool.FireSuppression >= tool.BlastShielding && tool.FireSuppression > 0.2f)
			return new Color(1.0f, 0.50f, 0.18f); // 防火阻燃：橙色
		if (tool.CombatPower >= tool.BlastShielding && tool.CombatPower > 0.2f)
			return new Color(0.94f, 0.28f, 0.30f); // 防卫武器：赤红
		if (tool.BlastShielding > 0.2f)
			return new Color(0.32f, 0.64f, 1.0f); // 防护盾牌：蔚蓝
		return new Color(0.95f, 0.78f, 0.24f);
	}

	private void SyncFallbackCharacters(IReadOnlyList<NPCAgent> agents, IReadOnlyList<AppearanceGene> genes, CityLayout? layout, NavigationGrid? navGrid, float renderAlpha)
	{
		if (_fallbackBodyMmi == null) return;

		int count = Math.Min(agents.Count, MaxPopulation);
		var bodyMm = _fallbackBodyMmi.Multimesh;
		var bagMm = _backpackMmi.Multimesh;
		var maskMm = _maskMmi.Multimesh;
		var taskRingMm = _taskWorkRingMmi.Multimesh;
		var ringMm = _ringMmi.Multimesh;

		int bodyIdx = 0, bagIdx = 0, maskIdx = 0, taskRingIdx = 0, ringIdx = 0;

		for (int i = 0; i < count; i++)
		{
			var npc = agents[i];
			if (npc.IsAlive && (npc.VehicleId != null || npc.ShelteredInId.HasValue || npc.IsBoardedEvacAircraft || npc.HasEscapedRegion)) continue;

			var gene = genes[i];
			var (ix, iz) = GetInterpolatedPos(npc, renderAlpha);
			float drawX = ix + (npc.IsAlive ? npc.VisualOffsetX : 0f);
			float drawZ = iz + (npc.IsAlive ? npc.VisualOffsetZ : 0f);
			float hx = (npc.IsAlive && npc.HasVisualHeadingOverride) ? npc.VisualHeadingX : npc.HeadingX;
			float hz = (npc.IsAlive && npc.HasVisualHeadingOverride) ? npc.VisualHeadingZ : npc.HeadingZ;
			float footY = WorldAndTrafficRenderer.SampleNpcFootY(npc, layout, navGrid);
			float yaw = Mathf.Atan2(hx, hz);
			var basis = Basis.FromEuler(new Vector3(npc.IsAlive ? 0f : Mathf.Pi * 0.5f, yaw, 0f));
			basis = basis.Scaled(new Vector3(gene.WidthScale, gene.HeightScale, gene.WidthScale));

			float celJumpY = 0f;
			if (npc.IsAlive && npc.VisualPose is NpcVisualPose.Cheering or NpcVisualPose.Celebrating)
			{
				bool grandNow = npc.VisualPose == NpcVisualPose.Celebrating;
				celJumpY = MathF.Abs(MathF.Sin((_animClock + npc.Id * 0.73f) * (grandNow ? 8.6f : 7.2f))) * (grandNow ? 0.78f : 0.48f);
			}
			var pos = new Vector3(drawX, npc.IsAlive ? footY + celJumpY : footY + 0.22f, drawZ);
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

			bool cheeringNow = npc.VisualPose is NpcVisualPose.Cheering or NpcVisualPose.Celebrating;
			if ((npc.VisualPose == NpcVisualPose.Working || cheeringNow) && taskRingIdx < MaxPopulation)
			{
				bool grandNow = npc.VisualPose == NpcVisualPose.Celebrating;
				float freq = grandNow ? 6.0f : (cheeringNow ? 4.8f : 3.8f);
				float pulse = (grandNow ? 1.45f : 1.0f) + MathF.Sin(_animClock * freq + npc.Id * 0.9f) * (grandNow ? 0.32f : 0.16f);
				var ringBasis = Basis.Identity.Scaled(new Vector3(pulse * 1.55f, 1.0f, pulse * 1.55f));
				taskRingMm.SetInstanceTransform(taskRingIdx, new Transform3D(ringBasis, new Vector3(drawX, footY + 0.11f, drawZ)));
				taskRingMm.SetInstanceColor(taskRingIdx, cheeringNow ? ResolveCelebrationColor(npc.Id, grandNow) : ResolveTaskRingColor(npc.ActiveTaskKind));
				taskRingIdx++;
			}

			if (ShowTacticalRings && ringIdx < MaxPopulation)
			{
				ringMm.SetInstanceTransform(ringIdx++, new Transform3D(Basis.Identity, new Vector3(npc.X, footY + 0.06f, npc.Z)));
			}
		}

		bodyMm.VisibleInstanceCount = bodyIdx;
		bagMm.VisibleInstanceCount = bagIdx;
		maskMm.VisibleInstanceCount = maskIdx;
		taskRingMm.VisibleInstanceCount = taskRingIdx;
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
