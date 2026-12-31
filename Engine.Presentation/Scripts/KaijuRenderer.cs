using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Core.Simulation;
using Core.Simulation.Disasters;
using Core.Simulation.World;
using Godot;

namespace Engine.Presentation.World;

/// <summary>
/// 全谱系怪兽 3D 热插拔渲染器：
/// 1. 三级模型加载：外置运行目录 Assets/Models/Kaiju/ (.glb/.gltf, GLTFDocument 免重打 .pck)
///    -> res://Assets/Models/Kaiju/ 打包资源 -> 5 套造型各异的低模程序化占位巨兽体（零报错开箱即玩）；
/// 2. Quaternius Ultimate Monsters 进 Godot 4 自动校准：Atan2(HeadingX, HeadingZ) 将 +Z 对齐前进方向、包围盒等比缩放至 35~50m、
///    剥离水平 Root Motion、脚底精确贴地（东南海湾阶段按水深上浮）、AnimationPlayer 关键词模糊循环映射；
/// 3. 融入 V2-A 哑光黏土画风（Roughness 0.85 + weathered_world_cover.gdshader），蓄力/咆哮触发 ACES Bloom，
///    头顶挂载复用 diegetic_badge.gdshader（RenderPriority=10, fog_disabled）的防雾预警浮牌。
/// </summary>
public partial class KaijuRenderer : Node3D
{
	private sealed class KaijuRig
	{
		public int KaijuId;
		public Node3D Root = null!;
		public Node3D ModelPivot = null!;
		public AnimationPlayer? AnimPlayer;
		public KaijuAnimSlot CurrentAnimSlot = KaijuAnimSlot.Idle;
		public readonly List<StandardMaterial3D> TunableMats = new();
		public Color BaseTint = Colors.Gray;
		public Color AccentEmission = Colors.Cyan;
		public Node3D? LeftWing;
		public Node3D? RightWing;
		public MeshInstance3D? BurrowRing;
		public MeshInstance3D? BreathBeam;
		public SubViewport? BadgeVp;
		public PanelContainer? BadgePanel;
		public StyleBoxFlat? BadgeStyle;
		public Label? BadgeLabel;
		public MeshInstance3D? BadgeQuad;
		public string LastBadgeText = string.Empty;
		public string ModelTier = "procedural";
	}

	private readonly Dictionary<KaijuArchetypeId, KaijuRosterEntry> _roster = new();
	private readonly Dictionary<int, KaijuRig> _rigs = new();
	private readonly List<Node3D> _minionNodes = new();
	private readonly Dictionary<KaijuArchetypeId, PackedScene?> _packedCache = new();
	private Texture2D? _fallbackAtlasTexture;
	private Shader? _weatheredShader;
	private Shader? _badgeShader;
	private Font? _badgeFont;
	private string _externalKaijuDir = string.Empty;
	private bool _cloudCpuLite;
	private float _clock;

	public void Initialize(string dataDir, bool cloudCpuLite)
	{
		_cloudCpuLite = cloudCpuLite;
		string baseDir = string.IsNullOrWhiteSpace(dataDir)
			? Path.Combine(ProjectSettings.GlobalizePath("res://.."))
			: dataDir;
		_externalKaijuDir = Path.Combine(baseDir, "Assets", "Models", "Kaiju");

		if (ResourceLoader.Exists("res://Shaders/weathered_world_cover.gdshader"))
			_weatheredShader = ResourceLoader.Load<Shader>("res://Shaders/weathered_world_cover.gdshader");
		if (ResourceLoader.Exists("res://Shaders/diegetic_badge.gdshader"))
			_badgeShader = ResourceLoader.Load<Shader>("res://Shaders/diegetic_badge.gdshader");

		_badgeFont = new SystemFont
		{
			FontNames = new[] { "PingFang SC", "Microsoft YaHei UI", "Noto Sans CJK SC", "Segoe UI", "Arial" },
			Antialiasing = TextServer.FontAntialiasing.Gray
		};

		_fallbackAtlasTexture = LoadFallbackAtlasTexture();
		LoadRosterJson();
	}

	private Texture2D? LoadFallbackAtlasTexture()
	{
		string extAtlas = Path.Combine(_externalKaijuDir, "Atlas_Monsters.png");
		if (File.Exists(extAtlas))
		{
			try
			{
				var img = Godot.Image.LoadFromFile(extAtlas);
				if (img != null && !img.IsEmpty())
				{
					GD.Print($"[KaijuRenderer] 已预载外置兜底贴图：{extAtlas}");
					return ImageTexture.CreateFromImage(img);
				}
			}
			catch (Exception ex)
			{
				GD.PushWarning($"[KaijuRenderer] 读取外置 Atlas_Monsters.png 失败：{ex.Message}");
			}
		}

		const string resAtlas = "res://Assets/Models/Kaiju/Atlas_Monsters.png";
		if (ResourceLoader.Exists(resAtlas))
		{
			try { return ResourceLoader.Load<Texture2D>(resAtlas); } catch { /* 静默回退 */ }
		}
		return null;
	}

	private void LoadRosterJson()
	{
		_roster.Clear();
		string? json = null;
		string extJson = Path.Combine(_externalKaijuDir, "kaiju_roster.json");
		if (File.Exists(extJson))
		{
			try { json = File.ReadAllText(extJson); } catch { /* 静默回退 */ }
		}
		if (string.IsNullOrWhiteSpace(json) && ResourceLoader.Exists("res://Assets/Models/Kaiju/kaiju_roster.json"))
		{
			using var f = Godot.FileAccess.Open("res://Assets/Models/Kaiju/kaiju_roster.json", Godot.FileAccess.ModeFlags.Read);
			if (f != null) json = f.GetAsText();
		}

		if (!string.IsNullOrWhiteSpace(json))
		{
			try
			{
				var cfg = JsonSerializer.Deserialize<KaijuRosterConfig>(json);
				if (cfg?.Roster != null)
				{
					foreach (var entry in cfg.Roster)
					{
						if (Enum.TryParse<KaijuArchetypeId>(entry.Archetype, ignoreCase: true, out var aid))
							_roster[aid] = entry;
					}
				}
			}
			catch (Exception ex)
			{
				GD.PushWarning($"[KaijuRenderer] 解析 kaiju_roster.json 失败，使用默认映射：{ex.Message}");
			}
		}

		foreach (var spec in KaijuArchetypeSpec.All)
		{
			if (!_roster.ContainsKey(spec.Id))
			{
				_roster[spec.Id] = new KaijuRosterEntry
				{
					Archetype = spec.Id.ToString(),
					ModelFile = $"{spec.DefaultModelStem}.gltf",
					MinionModelFile = spec.MinionModelStem != null ? $"{spec.MinionModelStem}.gltf" : null,
					TargetHeightMeters = spec.TargetHeightMeters,
					TintHex = spec.TintHex,
					AccentEmissionHex = spec.AccentEmissionHex
				};
			}
		}
	}

	public void Reset()
	{
		foreach (var rig in _rigs.Values)
			rig.Root.QueueFree();
		_rigs.Clear();

		for (int i = 0; i < _minionNodes.Count; i++)
			_minionNodes[i].QueueFree();
		_minionNodes.Clear();
	}

	public void Sync(SimulationEngine engine, float deltaSec)
	{
		_clock += deltaSec;
		var km = engine.ActiveKaijuModule;
		if (km == null || (!km.IsActive && !km.HasVisiblePrecursorShadows))
		{
			if (_rigs.Count > 0 || _minionNodes.Count > 0)
				Reset();
			return;
		}

		for (int i = 0; i < km.Kaijus.Count; i++)
		{
			var k = km.Kaijus[i];
			if (k.HasCompletedRetreat || k.IsAwaitingStaggeredOnset)
			{
				if (_rigs.TryGetValue(k.Id, out var doneRig))
					doneRig.Root.Visible = false;
				continue;
			}

			if (!_rigs.TryGetValue(k.Id, out var rig))
			{
				rig = CreateKaijuRig(k);
				_rigs[k.Id] = rig;
			}

			rig.Root.Visible = true;
			float terrainY = engine.Layout.SampleTerrainHeight(k.X, k.Z);
			// 海湾登岸阶段按水深上浮至水面附近（seaLevel = 0），地面精确贴合 SampleTerrainHeight
			float baseFootY = k.IsInWater ? MathF.Max(terrainY, CityLayout.SeaLevelBaseY - 2.2f) : terrainY;
			float worldY = baseFootY + k.YOffsetMeters;

			rig.Root.Position = new Vector3(k.X, worldY, k.Z);
			float yaw = MathF.Atan2(k.HeadingX, k.HeadingZ);
			rig.Root.Rotation = new Vector3(0f, yaw, 0f);

			// 呼吸起伏 / 翼皇扇翅 / 步态微摆
			float stride = MathF.Sin(_clock * (k.ArchetypeId == KaijuArchetypeId.SkySovereign ? 4.2f : 2.6f) + k.Id);
			if (rig.LeftWing != null && rig.RightWing != null)
			{
				rig.LeftWing.Rotation = new Vector3(0f, 0f, stride * 0.42f);
				rig.RightWing.Rotation = new Vector3(0f, 0f, -stride * 0.42f);
			}
			else if (k.State != KaijuBehaviorState.Burrowing)
			{
				rig.ModelPivot.Position = new Vector3(0f, MathF.Abs(stride) * 0.85f, 0f);
			}

			// 动画剪辑关键词模糊切换
			if (rig.AnimPlayer != null && rig.CurrentAnimSlot != k.DesiredAnimSlot)
			{
				rig.CurrentAnimSlot = k.DesiredAnimSlot;
				PlayFuzzyAnimation(rig.AnimPlayer, k.DesiredAnimSlot);
			}

			// 蓄力 / 咆哮时施加克制的呼吸微光（避免整只巨兽过曝炸白丢失皮肤纹理与立体阴影；--cloud-cpu-lite 自动关闭）
			float emitPower = 0f;
			if (!_cloudCpuLite)
			{
				float pulse = 0.78f + 0.22f * MathF.Sin(_clock * (6.0f + k.ChargeProgress * 8.0f));
				if (k.BreathBeamActive || k.RoarFlashTimerSec > 0f) emitPower = 0.52f + 0.14f * pulse;
				else if (k.ChargeProgress > 0.05f) emitPower = 0.04f + k.ChargeProgress * 0.36f * pulse;
			}
			for (int m = 0; m < rig.TunableMats.Count; m++)
			{
				var mat = rig.TunableMats[m];
				if (!_cloudCpuLite && emitPower > 0.03f)
				{
					mat.EmissionEnabled = true;
					mat.Emission = rig.AccentEmission.Darkened(0.24f);
					mat.EmissionEnergyMultiplier = emitPower;
				}
				else
				{
					mat.EmissionEnabled = false;
				}
			}

			// 潜行震动隆起预警圈
			if (rig.BurrowRing != null)
			{
				bool showBurrow = k.State == KaijuBehaviorState.Burrowing;
				rig.BurrowRing.Visible = showBurrow;
				if (showBurrow)
				{
					float pulse = 1.0f + MathF.Sin(_clock * 6.5f) * 0.25f;
					rig.BurrowRing.GlobalPosition = new Vector3(k.X, terrainY + 0.35f, k.Z);
					rig.BurrowRing.Scale = new Vector3(pulse, 1f, pulse);
				}
			}

			// 直线高热核能吐息射线
			if (rig.BreathBeam != null)
			{
				rig.BreathBeam.Visible = k.BreathBeamActive;
				if (k.BreathBeamActive)
				{
					Vector3 start = new(k.X, worldY + k.Spec.TargetHeightMeters * 0.72f, k.Z);
					Vector3 end = new(k.BreathEndX, engine.Layout.SampleTerrainHeight(k.BreathEndX, k.BreathEndZ) + 4.0f, k.BreathEndZ);
					Vector3 diff = end - start;
					float len = MathF.Max(1f, diff.Length());
					rig.BreathBeam.GlobalPosition = (start + end) * 0.5f;
					rig.BreathBeam.LookAt(end, Vector3.Up);
					rig.BreathBeam.Scale = new Vector3(1f, 1f, len);
				}
			}

			// 防雾 3D 预警浮牌（RenderPriority = 10）
			UpdateKaijuBadge(rig, k, terrainY, worldY);
		}

		// 同步母巢兽 2.5m 速攻子体
		SyncMinions(km.Minions, engine.Layout);
	}

	private void SyncMinions(IReadOnlyList<KaijuMinionEntity> minions, CityLayout layout)
	{
		while (_minionNodes.Count < minions.Count)
		{
			var minionRoot = CreateMinionVisualNode(_minionNodes.Count);
			AddChild(minionRoot);
			_minionNodes.Add(minionRoot);
		}

		for (int i = 0; i < _minionNodes.Count; i++)
		{
			var node = _minionNodes[i];
			if (i >= minions.Count || !minions[i].IsAlive)
			{
				node.Visible = false;
				continue;
			}
			var m = minions[i];
			float gy = layout.SampleTerrainHeight(m.X, m.Z);
			float hop = MathF.Abs(MathF.Sin(_clock * 11f + m.Id)) * 0.65f;
			node.Visible = true;
			node.Position = new Vector3(m.X, gy + hop, m.Z);
			node.Rotation = new Vector3(0f, MathF.Atan2(m.HeadingX, m.HeadingZ), 0f);
		}
	}

	private Node3D CreateMinionVisualNode(int index)
	{
		var root = new Node3D { Name = $"KaijuMinion_{index}" };
		string? minionFile = _roster.TryGetValue(KaijuArchetypeId.BroodMatriarch, out var entry)
			? entry.MinionModelFile
			: "Flying/Armabee.gltf";

		Node3D? model = !string.IsNullOrWhiteSpace(minionFile)
			? (TryLoadExternalGltf(minionFile, out _) ?? TryLoadPackedResource(minionFile, out _))
			: null;

		if (model != null)
		{
			// Atan2(HeadingX, HeadingZ) 已将本地 +Z 对齐前进方向，Quaternius 子体正面朝 +Z，保持 0° 零偏转
			var pivot = new Node3D { Rotation = Vector3.Zero };
			root.AddChild(pivot);
			pivot.AddChild(model);
			var dummyRig = new KaijuRig
			{
				BaseTint = Color.FromHtml("#5D7A36"),
				AccentEmission = Color.FromHtml("#A3E635")
			};
			CalibrateImportedModel(model, targetHeightMeters: 2.5f, dummyRig, tintMix: 0.14f);
			var ap = FindFirstAnimationPlayer(model);
			if (ap != null)
				PlayFuzzyAnimation(ap, KaijuAnimSlot.Move);
			return root;
		}

		// 无模型文件时回退为 2.5m 高辨识度球体占位
		root.AddChild(new MeshInstance3D
		{
			Position = new Vector3(0f, 1.25f, 0f),
			Mesh = new SphereMesh { Radius = 1.05f, Height = 2.5f, RadialSegments = 8, Rings = 6 },
			MaterialOverride = new StandardMaterial3D
			{
				AlbedoColor = new Color(0.56f, 0.74f, 0.24f),
				Roughness = 0.84f,
				EmissionEnabled = !_cloudCpuLite,
				Emission = new Color(0.65f, 0.92f, 0.20f),
				EmissionEnergyMultiplier = 0.35f
			},
			CastShadow = _cloudCpuLite ? GeometryInstance3D.ShadowCastingSetting.Off : GeometryInstance3D.ShadowCastingSetting.On
		});
		return root;
	}

	private KaijuRig CreateKaijuRig(KaijuEntity k)
	{
		var entry = _roster[k.ArchetypeId];
		Color tint = Color.FromHtml(entry.TintHex);
		Color accent = Color.FromHtml(entry.AccentEmissionHex);
		float targetH = Math.Clamp(entry.TargetHeightMeters, 28f, 62f);

		var root = new Node3D { Name = $"Kaiju_{k.Id}_{k.ArchetypeId}" };
		AddChild(root);

		var pivot = new Node3D { Name = "ModelPivot" };
		// Atan2(HeadingX, HeadingZ) 已将本地 +Z 对齐前进方向；Quaternius 模型与占位怪兽正面均朝 +Z，故保持 0° 零偏转
		pivot.Rotation = Vector3.Zero;
		root.AddChild(pivot);

		var rig = new KaijuRig
		{
			KaijuId = k.Id,
			Root = root,
			ModelPivot = pivot,
			BaseTint = tint,
			AccentEmission = accent
		};

		// 三级热插拔模型加载：外置 .glb/.gltf -> res://Assets/Models/Kaiju/ -> 程序化占位巨兽
		Node3D? modelNode = TryLoadExternalGltf(entry.ModelFile, out string tierTag);
		if (modelNode == null)
			modelNode = TryLoadPackedResource(entry.ModelFile, out tierTag);

		if (modelNode != null)
		{
			rig.ModelTier = tierTag;
			pivot.AddChild(modelNode);
			CalibrateImportedModel(modelNode, targetH, rig);
			rig.AnimPlayer = FindFirstAnimationPlayer(modelNode);
			if (rig.AnimPlayer != null)
				PlayFuzzyAnimation(rig.AnimPlayer, KaijuAnimSlot.Move);
			GD.Print($"[KaijuRenderer] 已加载 {k.Spec.DisplayName} ({tierTag}) → 目标高 {targetH:F0}m");
		}
		else
		{
			rig.ModelTier = "procedural";
			BuildProceduralPlaceholder(pivot, k.ArchetypeId, targetH, tint, accent, rig);
			GD.Print($"[KaijuRenderer] 未找到 {entry.ModelFile}，启用高辨识度程序化占位巨兽：{k.Spec.DisplayName} ({targetH:F0}m)");
		}

		// 潜行震动隆起预警环（供 SubterraneanWorm 使用）
		if (k.ArchetypeId == KaijuArchetypeId.SubterraneanWorm)
		{
			var ring = new MeshInstance3D
			{
				Name = "BurrowWarningRing",
				Visible = false,
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				Mesh = new TorusMesh { InnerRadius = 8.5f, OuterRadius = 11.2f, Rings = 24, RingSegments = 8 },
				MaterialOverride = new StandardMaterial3D
				{
					AlbedoColor = new Color(0.95f, 0.72f, 0.22f, 0.85f),
					Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
					ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
					DisableFog = true
				}
			};
			AddChild(ring);
			rig.BurrowRing = ring;
		}

		// 核能直线吐息射线（供 BreathTitan 使用）
		if (k.ArchetypeId == KaijuArchetypeId.BreathTitan)
		{
			var beam = new MeshInstance3D
			{
				Name = "AtomicBreathBeam",
				Visible = false,
				CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
				Mesh = new BoxMesh { Size = new Vector3(4.2f, 4.2f, 1.0f) },
				MaterialOverride = new StandardMaterial3D
				{
					AlbedoColor = new Color(0.35f, 0.94f, 1.0f, 0.88f),
					Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
					ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
					EmissionEnabled = true,
					Emission = new Color(0.16f, 0.84f, 0.96f),
					EmissionEnergyMultiplier = 2.4f,
					DisableFog = true
				}
			};
			AddChild(beam);
			rig.BreathBeam = beam;
		}

		SetupKaijuBadge(rig, root, accent);
		return rig;
	}

	private Node3D? TryLoadExternalGltf(string fileName, out string tierTag)
	{
		tierTag = "external";
		if (string.IsNullOrWhiteSpace(fileName)) return null;
		string? fullPath = KaijuModelPathResolver.ResolveFirstExistingFile(_externalKaijuDir, fileName);
		if (string.IsNullOrWhiteSpace(fullPath)) return null;

		try
		{
			var doc = new GltfDocument();
			var state = new GltfState();
			var err = doc.AppendFromFile(fullPath, state);
			if (err != Error.Ok) return null;
			string rel = Path.GetRelativePath(_externalKaijuDir, fullPath).Replace('\\', '/');
			tierTag = $"external:{rel}";
			return doc.GenerateScene(state) as Node3D;
		}
		catch (Exception ex)
		{
			GD.PushWarning($"[KaijuRenderer] 外置 GLTF 加载失败 {fullPath}：{ex.Message}");
			return null;
		}
	}

	private Node3D? TryLoadPackedResource(string fileName, out string tierTag)
	{
		tierTag = "res";
		if (string.IsNullOrWhiteSpace(fileName)) return null;
		var candidates = KaijuModelPathResolver.BuildCandidateRelativePaths(fileName);
		for (int i = 0; i < candidates.Count; i++)
		{
			string resPath = $"res://Assets/Models/Kaiju/{candidates[i]}";
			if (!ResourceLoader.Exists(resPath)) continue;
			try
			{
				var ps = ResourceLoader.Load<PackedScene>(resPath);
				var inst = ps?.Instantiate<Node3D>();
				if (inst != null)
				{
					tierTag = $"res:{candidates[i]}";
					return inst;
				}
			}
			catch
			{
				// 继续尝试下一候选相对路径
			}
		}
		return null;
	}

	private void CalibrateImportedModel(Node3D modelRoot, float targetHeightMeters, KaijuRig rig, float tintMix = 0.18f)
	{
		bool hasAabb = false;
		Aabb combined = new();
		var meshes = new List<MeshInstance3D>();
		CollectMeshes(modelRoot, meshes);

		foreach (var mi in meshes)
		{
			var localBox = mi.GetAabb();
			if (localBox.Size.Y > 0.001f || localBox.Size.X > 0.001f)
			{
				var relXf = GetTransformRelativeTo(modelRoot, mi);
				var transformedBox = relXf * localBox;
				if (!hasAabb) { combined = transformedBox; hasAabb = true; }
				else combined = combined.Merge(transformedBox);
			}

			mi.CastShadow = _cloudCpuLite ? GeometryInstance3D.ShadowCastingSetting.Off : GeometryInstance3D.ShadowCastingSetting.On;
			if (mi.Mesh != null)
			{
				for (int s = 0; s < mi.Mesh.GetSurfaceCount(); s++)
				{
					var srcMat = mi.GetActiveMaterial(s) ?? mi.Mesh.SurfaceGetMaterial(s);
					var mat = (srcMat?.Duplicate() as StandardMaterial3D) ?? new StandardMaterial3D();
					// 若 glTF 材质未自动解析出贴图，自动兜底挂载根目录 Atlas_Monsters.png
					if (mat.AlbedoTexture == null && _fallbackAtlasTexture != null)
						mat.AlbedoTexture = _fallbackAtlasTexture;

					mat.Roughness = 0.85f;
					mat.Metallic = 0.05f;
					if (tintMix > 0.001f)
						mat.AlbedoColor = mat.AlbedoColor.Lerp(rig.BaseTint, tintMix);
					if (!_cloudCpuLite && _weatheredShader != null)
					{
						var ov = new ShaderMaterial { Shader = _weatheredShader };
						ov.SetShaderParameter("u_cover_color", rig.BaseTint.Lightened(0.2f));
						ov.SetShaderParameter("u_cover_amount", 0.22f);
						ov.SetShaderParameter("u_wash_alpha", 0.14f);
						mi.MaterialOverlay = ov;
					}
					mi.SetSurfaceOverrideMaterial(s, mat);
					rig.TunableMats.Add(mat);
				}
			}
		}

		if (hasAabb && combined.Size.Y > 0.01f)
		{
			float scale = targetHeightMeters / combined.Size.Y;
			modelRoot.Scale = new Vector3(scale, scale, scale);
			modelRoot.Position = new Vector3(0f, -combined.Position.Y * scale, 0f);
		}
	}

	private static Transform3D GetTransformRelativeTo(Node3D ancestor, Node3D node)
	{
		Transform3D acc = Transform3D.Identity;
		Node? cur = node;
		while (cur != null && cur != ancestor)
		{
			if (cur is Node3D n3)
				acc = n3.Transform * acc;
			cur = cur.GetParent();
		}
		return acc;
	}

	private void BuildProceduralPlaceholder(Node3D parent, KaijuArchetypeId id, float h, Color tint, Color accent, KaijuRig rig)
	{
		var bodyMat = new StandardMaterial3D { AlbedoColor = tint, Roughness = 0.86f, Metallic = 0.04f };
		var spineMat = new StandardMaterial3D { AlbedoColor = accent.Darkened(0.15f), Roughness = 0.55f };
		rig.TunableMats.Add(spineMat);

		var root = new Node3D();
		parent.AddChild(root);

		void AddBox(string name, Vector3 pos, Vector3 size, Material mat, Vector3 rot = default)
		{
			var mi = new MeshInstance3D
			{
				Name = name,
				Position = pos,
				Rotation = rot,
				Mesh = new BoxMesh { Size = size },
				MaterialOverride = mat,
				CastShadow = _cloudCpuLite ? GeometryInstance3D.ShadowCastingSetting.Off : GeometryInstance3D.ShadowCastingSetting.On
			};
			if (!_cloudCpuLite && _weatheredShader != null && mat == bodyMat)
			{
				var ov = new ShaderMaterial { Shader = _weatheredShader };
				ov.SetShaderParameter("u_cover_amount", 0.20f);
				ov.SetShaderParameter("u_wash_alpha", 0.14f);
				mi.MaterialOverlay = ov;
			}
			root.AddChild(mi);
		}

		switch (id)
		{
			case KaijuArchetypeId.BreathTitan:
				// 深海核能巨蜥：厚躯 + 粗尾 + 发光背鳍排 + 长吻头
				AddBox("Body", new Vector3(0, h * 0.44f, 0), new Vector3(h * 0.30f, h * 0.52f, h * 0.34f), bodyMat, new Vector3(-0.22f, 0, 0));
				AddBox("Head", new Vector3(0, h * 0.82f, h * 0.14f), new Vector3(h * 0.20f, h * 0.18f, h * 0.32f), bodyMat);
				AddBox("Tail", new Vector3(0, h * 0.22f, -h * 0.42f), new Vector3(h * 0.16f, h * 0.18f, h * 0.65f), bodyMat, new Vector3(0.28f, 0, 0));
				for (int i = 0; i < 4; i++)
					AddBox($"DorsalFin_{i}", new Vector3(0, h * (0.28f + i * 0.14f), -h * (0.24f - i * 0.08f)), new Vector3(h * 0.05f, h * 0.12f, h * 0.09f), spineMat);
				break;

			case KaijuArchetypeId.ApexBrawler:
				// 泰坦巨猿：宽肩巨胸 + 粗壮长臂 + 双拳
				AddBox("Torso", new Vector3(0, h * 0.52f, 0), new Vector3(h * 0.48f, h * 0.46f, h * 0.32f), bodyMat, new Vector3(0.18f, 0, 0));
				AddBox("Head", new Vector3(0, h * 0.82f, h * 0.10f), new Vector3(h * 0.24f, h * 0.22f, h * 0.24f), bodyMat);
				AddBox("ArmL", new Vector3(-h * 0.34f, h * 0.36f, h * 0.12f), new Vector3(h * 0.16f, h * 0.56f, h * 0.16f), spineMat);
				AddBox("ArmR", new Vector3(h * 0.34f, h * 0.36f, h * 0.12f), new Vector3(h * 0.16f, h * 0.56f, h * 0.16f), spineMat);
				AddBox("LegL", new Vector3(-h * 0.14f, h * 0.16f, 0), new Vector3(h * 0.16f, h * 0.32f, h * 0.18f), bodyMat);
				AddBox("LegR", new Vector3(h * 0.14f, h * 0.16f, 0), new Vector3(h * 0.16f, h * 0.32f, h * 0.18f), bodyMat);
				break;

			case KaijuArchetypeId.SkySovereign:
				// 灾厄翼皇：翼展 62m 可扇翅双翼 + 流线龙躯
				AddBox("Fuselage", new Vector3(0, 0, 0), new Vector3(8f, 8f, 34f), bodyMat);
				AddBox("Head", new Vector3(0, 2f, 20f), new Vector3(6f, 5.5f, 10f), spineMat);
				var lw = new Node3D { Name = "LeftWing", Position = new Vector3(-4f, 2f, 2f) };
				var rw = new Node3D { Name = "RightWing", Position = new Vector3(4f, 2f, 2f) };
				root.AddChild(lw);
				root.AddChild(rw);
				lw.AddChild(new MeshInstance3D { Position = new Vector3(-15f, 0, -2f), Mesh = new BoxMesh { Size = new Vector3(30f, 1.4f, 14f) }, MaterialOverride = bodyMat });
				rw.AddChild(new MeshInstance3D { Position = new Vector3(15f, 0, -2f), Mesh = new BoxMesh { Size = new Vector3(30f, 1.4f, 14f) }, MaterialOverride = bodyMat });
				rig.LeftWing = lw;
				rig.RightWing = rw;
				break;

			case KaijuArchetypeId.SubterraneanWorm:
				// 地脉钻地兽：节肢巨环虫躯 + 发光口器
				for (int s = 0; s < 5; s++)
				{
					float r = h * (0.16f + (s == 4 ? 0.04f : 0f));
					root.AddChild(new MeshInstance3D
					{
						Position = new Vector3(0, h * (0.12f + s * 0.18f), s * 0.8f),
						Mesh = new CylinderMesh { TopRadius = r, BottomRadius = r * 0.92f, Height = h * 0.22f, RadialSegments = 12 },
						MaterialOverride = s % 2 == 0 ? bodyMat : spineMat
					});
				}
				break;

			case KaijuArchetypeId.BroodMatriarch:
				// 深渊母巢兽：多足甲壳 + 发光毒囊腹
				AddBox("Carapace", new Vector3(0, h * 0.42f, 0), new Vector3(h * 0.44f, h * 0.30f, h * 0.48f), bodyMat);
				root.AddChild(new MeshInstance3D
				{
					Position = new Vector3(0, h * 0.56f, -h * 0.22f),
					Mesh = new SphereMesh { Radius = h * 0.24f, Height = h * 0.38f, RadialSegments = 12, Rings = 8 },
					MaterialOverride = spineMat
				});
				for (int lg = -1; lg <= 1; lg += 2)
				{
					for (int p = -1; p <= 1; p++)
						AddBox($"Leg_{lg}_{p}", new Vector3(lg * h * 0.32f, h * 0.18f, p * h * 0.16f), new Vector3(h * 0.10f, h * 0.38f, h * 0.10f), bodyMat);
				}
				break;
		}
	}

	private void SetupKaijuBadge(KaijuRig rig, Node3D parent, Color accent)
	{
		var vp = new SubViewport
		{
			Name = $"KaijuBadgeVP_{rig.KaijuId}",
			Size = new Vector2I(300, 68),
			TransparentBg = true,
			Disable3D = true,
			RenderTargetUpdateMode = SubViewport.UpdateMode.Once
		};
		parent.AddChild(vp);

		var style = new StyleBoxFlat
		{
			BgColor = new Color(0.10f, 0.04f, 0.05f, 0.88f),
			BorderColor = accent,
			BorderWidthLeft = 3, BorderWidthRight = 3, BorderWidthTop = 3, BorderWidthBottom = 3,
			CornerRadiusTopLeft = 12, CornerRadiusTopRight = 12, CornerRadiusBottomLeft = 12, CornerRadiusBottomRight = 12,
			ContentMarginLeft = 12, ContentMarginRight = 12, ContentMarginTop = 5, ContentMarginBottom = 5
		};
		var panel = new PanelContainer { AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f };
		panel.AddThemeStyleboxOverride("panel", style);
		vp.AddChild(panel);

		var lbl = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			SizeFlagsVertical = Control.SizeFlags.ExpandFill
		};
		if (_badgeFont != null) lbl.AddThemeFontOverride("font", _badgeFont);
		lbl.AddThemeFontSizeOverride("font_size", 24);
		lbl.AddThemeColorOverride("font_color", new Color(1.0f, 0.96f, 0.88f));
		lbl.AddThemeColorOverride("font_outline_color", new Color(0.02f, 0.03f, 0.06f, 0.95f));
		lbl.AddThemeConstantOverride("outline_size", 4);
		panel.AddChild(lbl);

		Material mat = _badgeShader != null
			? new ShaderMaterial { Shader = _badgeShader, RenderPriority = 10 }
			: new StandardMaterial3D
			{
				AlbedoTexture = vp.GetTexture(),
				Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
				ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
				DisableFog = true,
				BillboardMode = BaseMaterial3D.BillboardModeEnum.Enabled,
				RenderPriority = 10
			};
		if (mat is ShaderMaterial sm)
			sm.SetShaderParameter("u_badge_tex", vp.GetTexture());

		var quad = new MeshInstance3D
		{
			Name = "KaijuWarningBadge",
			Visible = false,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Mesh = new QuadMesh { Size = new Vector2(28f, 6.4f) },
			MaterialOverride = mat
		};
		parent.AddChild(quad);

		rig.BadgeVp = vp;
		rig.BadgePanel = panel;
		rig.BadgeStyle = style;
		rig.BadgeLabel = lbl;
		rig.BadgeQuad = quad;
	}

	private static void UpdateKaijuBadge(KaijuRig rig, KaijuEntity k, float terrainY, float worldY)
	{
		if (rig.BadgeQuad == null || rig.BadgeLabel == null || rig.BadgeVp == null) return;
		bool show = !string.IsNullOrWhiteSpace(k.ActiveWarningText);
		rig.BadgeQuad.Visible = show;
		if (!show) return;

		float badgeY = k.State == KaijuBehaviorState.Burrowing
			? terrainY + 14f
			: worldY + k.Spec.TargetHeightMeters + 12f;
		rig.BadgeQuad.GlobalPosition = new Vector3(k.X, badgeY, k.Z);

		if (!string.Equals(rig.LastBadgeText, k.ActiveWarningText, StringComparison.Ordinal))
		{
			rig.LastBadgeText = k.ActiveWarningText;
			rig.BadgeLabel.Text = k.ActiveWarningText;
			rig.BadgeVp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
		}
	}

	private static void CollectMeshes(Node node, List<MeshInstance3D> outList)
	{
		if (node is MeshInstance3D mi) outList.Add(mi);
		foreach (Node child in node.GetChildren())
			CollectMeshes(child, outList);
	}

	private static AnimationPlayer? FindFirstAnimationPlayer(Node node)
	{
		if (node is AnimationPlayer ap) return ap;
		foreach (Node child in node.GetChildren())
		{
			var found = FindFirstAnimationPlayer(child);
			if (found != null) return found;
		}
		return null;
	}

	private static void PlayFuzzyAnimation(AnimationPlayer ap, KaijuAnimSlot slot)
	{
		string[] clips = ap.GetAnimationList();
		string? match = KaijuAnimationMatcher.MatchClipName(clips, slot);
		if (string.IsNullOrWhiteSpace(match)) return;
		var anim = ap.GetAnimation(match);
		if (anim != null && slot is KaijuAnimSlot.Idle or KaijuAnimSlot.Move)
			anim.LoopMode = Animation.LoopModeEnum.Linear;
		ap.Play(match);
	}
}
