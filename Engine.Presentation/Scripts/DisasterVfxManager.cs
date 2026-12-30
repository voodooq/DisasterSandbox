using System;
using System.Collections.Generic;
using Core.Simulation;
using Core.Simulation.Broadcast;
using Core.Simulation.Disasters;
using Core.Simulation.World;
using Engine.Presentation.Camera;
using Godot;

namespace Engine.Presentation.World;

/// <summary>
/// 电影级真实灾难演出与全场景气候系统（纯 GPU MultiMesh + 体积云 Shader + 动态光照氛围 + 相机震动）：
/// 1. 实时联动全场景大气、天空色彩、太阳光温强弱与距离空气雾（前兆渐暗 → 爆发气候剧变 → 化解恢复晴朗）；
/// 2. 彻底告别塑料圆柱：用 volumetric_hazard_cloud.gdshader 渲染贴地翻滚、菲涅尔羽化融合的真实暴雪/毒云/尘霾/熔岩灰海；
/// 3. 3D 空间动态天气降水流（斜飞暴风雪 / 高速酸雨雨丝 / 飘落火山灰 / 悬浮孢子微粒，随空间覆盖范围自然疏密）；
/// 4. 高空 320m 斜坠陨石尾焰弹道 → 触地轰然引爆 + 碎石飞溅 + 镜头震动；
/// 5. 240m 云层多段锯齿分支闪电（双次闪回 + 全城蓝白照亮）；
/// 6. 175m 弯曲旋转龙卷风漏斗云柱 + 盘旋飞舞建筑残骸（严格跟踪移动风暴眼坐标）；
/// 7. 7.8 级地震/泥石流真实高频震屏 + 滚滚土褐尘柱 + 翻滚混凝土碎块。
/// </summary>
public partial class DisasterVfxManager : Node3D
{
	private enum WeatherPrecipMode : byte
	{
		None = 0,
		BlizzardSnow = 1,
		AcidOrHeavyRain = 2,
		VolcanicAsh = 3,
		SporesOrNano = 4,
		Sandstorm = 5
	}

	private static bool IsSandstormDisasterName(string? name) =>
		!string.IsNullOrEmpty(name)
		&& (name.Contains("沙", StringComparison.Ordinal)
			|| name.Contains("尘", StringComparison.Ordinal)
			|| name.Contains("荒漠", StringComparison.Ordinal)
			|| name.Contains("黑风", StringComparison.Ordinal));

	private static bool IsBlizzardDisasterName(string? name) =>
		!string.IsNullOrEmpty(name)
		&& (name.Contains("雪", StringComparison.Ordinal)
			|| name.Contains("冰", StringComparison.Ordinal)
			|| name.Contains("寒", StringComparison.Ordinal)
			|| name.Contains("冻", StringComparison.Ordinal)
			|| name.Contains("霜", StringComparison.Ordinal));

	private static bool IsTsunamiDisasterName(string? name) =>
		!string.IsNullOrEmpty(name)
		&& (name.Contains("海啸", StringComparison.Ordinal)
			|| name.Contains("倒灌", StringComparison.Ordinal)
			|| name.Contains("洪水", StringComparison.Ordinal)
			|| name.Contains("潮", StringComparison.Ordinal)
			|| name.Contains("浪", StringComparison.Ordinal)
			|| name.Contains("淹", StringComparison.Ordinal));

	private struct ActiveExplosion
	{
		public Vector3 Pos;
		public float Radius;
		public float Age;
		public float Duration;
		public float Seed;
		public DisasterVfxType Kind;
	}

	private struct ActiveMeteor
	{
		public Vector3 StartPos;
		public Vector3 TargetPos;
		public float Radius;
		public float Age;
		public float FlightDuration;
		public float TrailTimer;
	}

	private struct ActiveLightning
	{
		public Vector3[] SegmentStarts;
		public Vector3[] SegmentEnds;
		public float[] Thicknesses;
		public float Age;
		public float Duration;
	}

	private struct ActiveSmokePuff
	{
		public Vector3 Pos;
		public Vector3 Vel;
		public float StartRadius;
		public float EndRadius;
		public float Age;
		public float Duration;
		public float Seed;
		public float FireBounce;
		public Color Tint;
		public bool UseVolumetricTint;
	}

	private struct ActiveSpark
	{
		public Vector3 Pos;
		public Vector3 Vel;
		public float Age;
		public float Duration;
		public float Scale;
		public bool IsPlasma;
	}

	private struct ActiveDebris
	{
		public Vector3 Pos;
		public Vector3 Vel;
		public Vector3 Rot;
		public Vector3 AngVel;
		public Vector3 Scale;
		public Color Color;
		public float Age;
		public float Duration;
	}

	private struct PrecipParticle
	{
		public Vector3 Offset; // 相对于相机焦点锚点的局部偏移
		public float Phase;
		public float SpeedMul;
		public float SizeMul;
	}

	private struct FlashLightSlot
	{
		public OmniLight3D Light;
		public float Age;
		public float Duration;
		public float PeakEnergy;
	}

	private struct SkySmokeArc
	{
		public Vector3 Start;
		public Vector3 Control;
		public Vector3 End;
		public float Age;
		public float Duration;
		public float Width;
	}

	private struct RubbleStamp
	{
		public Transform3D Transform;
		public Color Color;
	}

	private MultiMeshInstance3D _flameMmi = null!;
	private MultiMeshInstance3D _fireballMmi = null!;
	private MultiMeshInstance3D _smokeMmi = null!;
	private ShaderMaterial? _smokeShaderMat;
	private MultiMeshInstance3D _hazardCloudMmi = null!;
	private MultiMeshInstance3D _shockwaveMmi = null!;
	private MultiMeshInstance3D _beamMmi = null!;
	private MultiMeshInstance3D _lightningMmi = null!;
	private MultiMeshInstance3D _sparkMmi = null!;
	private MultiMeshInstance3D _debrisMmi = null!;
	private MultiMeshInstance3D _precipMmi = null!;
	private MultiMeshInstance3D _scorchCraterMmi = null!;
	private MultiMeshInstance3D _permRubbleMmi = null!;
	private MultiMeshInstance3D _smokeArcMmi = null!;

	private readonly List<ActiveExplosion> _explosions = new(32);
	private readonly List<ActiveMeteor> _meteors = new(16);
	private readonly List<ActiveLightning> _lightnings = new(12);
	private readonly List<ActiveSmokePuff> _smokePuffs = new(260);
	private readonly List<ActiveSpark> _sparks = new(760);
	private readonly List<ActiveDebris> _debris = new(320);
	private readonly List<SkySmokeArc> _smokeArcs = new(MiniatureBattlefieldConfig.MaxSkySmokeArcTrails);
	private readonly BoundedRingBuffer<Transform3D> _scorchCraterRing = new(MiniatureBattlefieldConfig.MaxPermanentScorchCraters);
	private readonly BoundedRingBuffer<RubbleStamp> _permRubbleRing = new(MiniatureBattlefieldConfig.MaxPermanentRubblePieces);
	private readonly PrecipParticle[] _precipPool = new PrecipParticle[1100];
	private readonly FlashLightSlot[] _flashLights = new FlashLightSlot[6];
	private readonly Random _vfxRng = new();
	private bool _craterDirty;
	private bool _rubbleDirty;
	private bool _cloudCpuLite;
	private BiomeThemeProfile _activeBiomeTheme = MiniatureBattlefieldConfig.GetPreset(BiomeThemeKind.Temperate);

	// 场景大气与相机引用（平滑演进真实天气光照与震屏）
	private WorldEnvironment? _worldEnv;
	private DirectionalLight3D? _sunLight;
	private GodCameraController? _camera;
	private Color _curSkyTop = new(0.10f, 0.16f, 0.28f);
	private Color _curSkyHorizon = new(0.24f, 0.30f, 0.42f);
	private Color _curFogColor = new(MiniatureBattlefieldConfig.DefaultStudioBg.R, MiniatureBattlefieldConfig.DefaultStudioBg.G, MiniatureBattlefieldConfig.DefaultStudioBg.B);
	private float _curFogDensity = MiniatureBattlefieldConfig.DefaultStudioFogDensity;
	private Color _curSunColor = new(MiniatureBattlefieldConfig.DefaultStudioSunColor.R, MiniatureBattlefieldConfig.DefaultStudioSunColor.G, MiniatureBattlefieldConfig.DefaultStudioSunColor.B);
	private Color _curAmbientColor = new(MiniatureBattlefieldConfig.DefaultStudioAmbientColor.R, MiniatureBattlefieldConfig.DefaultStudioAmbientColor.G, MiniatureBattlefieldConfig.DefaultStudioAmbientColor.B);
	private float _curSunEnergy = MiniatureBattlefieldConfig.DefaultStudioSunEnergy;
	private float _curAmbientEnergy = MiniatureBattlefieldConfig.DefaultStudioAmbientEnergy;

	private float _clock;
	private float _emberSpawnAccum;
	private float _grandCelebrationRemainSec;
	private float _celebrationFireworkAccum;
	private readonly List<Vector3> _celebrationAnchors = new(8);
	private float _lightningFlashBoost;
	private Action<Color, float>? _onStudioStateUpdated;

	public void BindSceneAtmosphere(WorldEnvironment? worldEnv, DirectionalLight3D? sunLight, GodCameraController? camera, bool cloudCpuLite = false, Action<Color, float>? onStudioStateUpdated = null)
	{
		_worldEnv = worldEnv;
		_sunLight = sunLight;
		_camera = camera;
		_cloudCpuLite = cloudCpuLite;
		_onStudioStateUpdated = onStudioStateUpdated;
		ApplyBattlefieldLightingSettings();
	}

	/// <summary>
	/// 切换本局微缩战场地貌气候主题（灾前统一保持温暖日落桃金/沙褐摄影棚，随临近灾爆平滑过渡至对应灾种冷蓝/暗灰/烟红氛围）
	/// </summary>
	public void ApplyBiomeTheme(BiomeThemeProfile theme)
	{
		_activeBiomeTheme = theme;
		_curSkyTop = new Color(MiniatureBattlefieldConfig.DefaultStudioBg.R, MiniatureBattlefieldConfig.DefaultStudioBg.G, MiniatureBattlefieldConfig.DefaultStudioBg.B);
		_curSkyHorizon = _curSkyTop;
		_curFogColor = _curSkyTop;
		_curFogDensity = MiniatureBattlefieldConfig.DefaultStudioFogDensity;
		_curSunColor = new Color(MiniatureBattlefieldConfig.DefaultStudioSunColor.R, MiniatureBattlefieldConfig.DefaultStudioSunColor.G, MiniatureBattlefieldConfig.DefaultStudioSunColor.B);
		_curAmbientColor = new Color(MiniatureBattlefieldConfig.DefaultStudioAmbientColor.R, MiniatureBattlefieldConfig.DefaultStudioAmbientColor.G, MiniatureBattlefieldConfig.DefaultStudioAmbientColor.B);
		_curSunEnergy = MiniatureBattlefieldConfig.DefaultStudioSunEnergy;
		_curAmbientEnergy = MiniatureBattlefieldConfig.DefaultStudioAmbientEnergy;
		ApplyBattlefieldLightingSettings();
	}

	private void ApplyBattlefieldLightingSettings()
	{
		if (_sunLight != null)
		{
			// 30° 低斜阳 + 34° 侧向偏航，在 26° 长焦下投射出电影感十足的修长微缩硬阴影
			_sunLight.RotationDegrees = new Vector3(-MiniatureBattlefieldConfig.SunPitchDeg, 34.0f, 0f);
			_sunLight.ShadowEnabled = !_cloudCpuLite;
			_sunLight.DirectionalShadowMaxDistance = MiniatureBattlefieldConfig.ShadowMaxDistanceMeters;
			_sunLight.DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits;
		}

		if (_worldEnv?.Environment is Godot.Environment env)
		{
			env.TonemapMode = Godot.Environment.ToneMapper.Aces;
			env.GlowEnabled = !_cloudCpuLite;
			env.GlowIntensity = 0.72f;
			env.GlowStrength = 0.92f;
			env.GlowBloom = 0.22f;
			env.GlowHdrThreshold = MiniatureBattlefieldConfig.BloomHdrThreshold;
			env.GlowBlendMode = Godot.Environment.GlowBlendModeEnum.Additive;

			// 长焦深度精调 SSAO 半径，--cloud-cpu-lite 自动降级关闭以保障 2核4G CPU 帧率
			env.SsaoEnabled = !_cloudCpuLite;
			env.SsaoRadius = MiniatureBattlefieldConfig.SsaoRadius;
			env.SsaoIntensity = MiniatureBattlefieldConfig.SsaoIntensity;
		}
	}

	public override void _Ready()
	{
		var fireShader = ResourceLoader.Load<Shader>("res://Shaders/stylized_fire.gdshader");
		var smokeShader = ResourceLoader.Load<Shader>("res://Shaders/rolling_smoke.gdshader");
		var energyShader = ResourceLoader.Load<Shader>("res://Shaders/energy_shockwave.gdshader");
		var cloudShader = ResourceLoader.Load<Shader>("res://Shaders/volumetric_hazard_cloud.gdshader");

		// 1. 高细分摇曳烈焰簇（渲染优先级 1，高于透明海湾 -2，低于 3D 浮牌 10）
		var flameMesh = new CylinderMesh
		{
			TopRadius = 0.08f, BottomRadius = 0.65f, Height = 1.0f,
			RadialSegments = 10, Rings = 6, CapTop = false, CapBottom = false
		};
		_flameMmi = CreateCustomPool("DynamicFlames", flameMesh, 4096, fireShader, useColors: false, renderPriority: 1);

		// 2. 爆炸火球与坠落陨石炽核
		var fireballMesh = new SphereMesh { Radius = 0.5f, RadialSegments = 14, Rings = 10 };
		_fireballMmi = CreateCustomPool("ExplosionFireballs", fireballMesh, 160, fireShader, useColors: false, renderPriority: 1);

		// 3. 翻滚火灾与爆炸黑烟团（保存 ShaderMaterial 引用以每帧注入方向光 u_sun_dir / u_sun_color）
		var smokeMesh = new SphereMesh { Radius = 0.55f, RadialSegments = 12, Rings = 8 };
		_smokeMmi = CreateCustomPool("RollingSmoke", smokeMesh, 2048, smokeShader, useColors: false, renderPriority: 1);
		_smokeShaderMat = _smokeMmi.MaterialOverride as ShaderMaterial;

		// 3.5 V1 永久焦黑弹坑环形复用池（<= 100，贴地 QuadMesh + 柔边焦黑纹理，兼容 Forward+ 与 gl_compatibility）
		_scorchCraterMmi = CreateScorchCraterPool("PermanentScorchCraters", MiniatureBattlefieldConfig.MaxPermanentScorchCraters);

		// 3.6 V1 永久碎瓦砾 MultiMesh 环形复用池（<= 400）
		var permRubbleMesh = new BoxMesh { Size = new Vector3(1.0f, 0.45f, 0.85f) };
		_permRubbleMmi = CreateLitDebrisPool("PermanentRubblePool", permRubbleMesh, MiniatureBattlefieldConfig.MaxPermanentRubblePieces);

		// 3.7 V1 高对比白色烟弧弹道拖尾（<= 24 条 × 12 段）
		var arcSegMesh = new BoxMesh { Size = new Vector3(1.0f, 1.0f, 1.0f) };
		_smokeArcMmi = CreateColorPool("SkySmokeArcTrails", arcSegMesh, MiniatureBattlefieldConfig.MaxSkySmokeArcTrails * 12, transparentAlpha: 0.62f);

		// 4. 体积感灾害翻滚云海 + 龙卷风漏斗柱 + 地震尘暴云（彻底取代假塑料圆柱！）
		var cloudMesh = new SphereMesh { Radius = 0.58f, RadialSegments = 12, Rings = 8 };
		_hazardCloudMmi = CreateCustomPool("VolumetricHazardClouds", cloudMesh, 2600, cloudShader, useColors: true, renderPriority: 1);

		// 5. 地面冲击波光环
		var ringMesh = new TorusMesh { InnerRadius = 0.78f, OuterRadius = 1.0f, Rings = 24, RingSegments = 8 };
		_shockwaveMmi = CreateCustomPool("ShockwaveRings", ringMesh, 128, energyShader, useColors: false);

		// 6. 外星轨道通天光柱
		var beamMesh = new CylinderMesh { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 1.0f, RadialSegments = 16, Rings = 4, CapTop = false, CapBottom = false };
		_beamMmi = CreateCustomPool("OrbitalBeams", beamMesh, 32, energyShader, useColors: false);

		// 7. 高空锯齿闪电折线段池（加法 HDR 辉光）
		var boltMesh = new BoxMesh { Size = new Vector3(1.0f, 1.0f, 1.0f) };
		_lightningMmi = CreateCustomPool("LightningBolts", boltMesh, 280, energyShader, useColors: false);

		// 8. 高速飞溅火星 / 电浆 / 陨石尾迹火花
		var sparkMesh = new BoxMesh { Size = new Vector3(0.28f, 0.28f, 1.0f) };
		_sparkMmi = CreateCustomPool("EmberSparks", sparkMesh, 800, energyShader, useColors: false);

		// 9. 受光照真实实体碎石/瓦砾/龙卷风残骸池
		var debrisMesh = new BoxMesh { Size = new Vector3(1.0f, 0.72f, 0.85f) };
		_debrisMmi = CreateLitDebrisPool("PhysicalDebris", debrisMesh, 360);

		// 10. 3D 空间动态天气降水粒子池（暴风雪 / 酸雨丝 / 火山灰 / 飘浮孢子）
		var precipMesh = new BoxMesh { Size = new Vector3(0.22f, 1.0f, 0.22f) };
		_precipMmi = CreateColorPool("WeatherPrecipitation", precipMesh, _precipPool.Length, transparentAlpha: 0.76f);

		for (int i = 0; i < _precipPool.Length; i++)
		{
			_precipPool[i] = new PrecipParticle
			{
				Offset = new Vector3(
					(float)(_vfxRng.NextDouble() * 2 - 1) * 165f,
					(float)_vfxRng.NextDouble() * 110f,
					(float)(_vfxRng.NextDouble() * 2 - 1) * 165f),
				Phase = (float)_vfxRng.NextDouble() * 100f,
				SpeedMul = 0.75f + (float)_vfxRng.NextDouble() * 0.55f,
				SizeMul = 0.70f + (float)_vfxRng.NextDouble() * 0.70f
			};
		}

		// 11. 动态闪光点光源池
		for (int i = 0; i < _flashLights.Length; i++)
		{
			var light = new OmniLight3D
			{
				Name = $"ExplosionFlash_{i}",
				Visible = false,
				OmniRange = 120f,
				OmniAttenuation = 1.5f,
				ShadowEnabled = false
			};
			AddChild(light);
			_flashLights[i] = new FlashLightSlot { Light = light };
		}
	}

	private MultiMeshInstance3D CreateCustomPool(string name, Mesh mesh, int capacity, Shader? shader, bool useColors, int renderPriority = 0)
	{
		var mmi = new MultiMeshInstance3D
		{
			Name = name,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
		};
		if (shader != null)
		{
			var sm = new ShaderMaterial { Shader = shader };
			sm.RenderPriority = renderPriority;
			mmi.MaterialOverride = sm;
		}

		mmi.Multimesh = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = useColors,
			UseCustomData = true,
			InstanceCount = capacity,
			VisibleInstanceCount = 0,
			Mesh = mesh
		};
		AddChild(mmi);
		return mmi;
	}

	private MultiMeshInstance3D CreateColorPool(string name, Mesh mesh, int capacity, float transparentAlpha)
	{
		var mmi = new MultiMeshInstance3D
		{
			Name = name,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
		};
		mmi.MaterialOverride = new StandardMaterial3D
		{
			VertexColorUseAsAlbedo = true,
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
			AlbedoColor = new Color(1f, 1f, 1f, transparentAlpha)
		};
		mmi.Multimesh = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = true,
			InstanceCount = capacity,
			VisibleInstanceCount = 0,
			Mesh = mesh
		};
		AddChild(mmi);
		return mmi;
	}

	private MultiMeshInstance3D CreateLitDebrisPool(string name, Mesh mesh, int capacity)
	{
		var mmi = new MultiMeshInstance3D { Name = name };
		mmi.MaterialOverride = new StandardMaterial3D
		{
			VertexColorUseAsAlbedo = true,
			Roughness = 0.88f,
			Metallic = 0.08f
		};
		mmi.Multimesh = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = true,
			InstanceCount = capacity,
			VisibleInstanceCount = 0,
			Mesh = mesh
		};
		AddChild(mmi);
		return mmi;
	}

	private MultiMeshInstance3D CreateScorchCraterPool(string name, int capacity)
	{
		// 程序化生成 128×128 柔边焦黑弹坑贴图（中心深炭焦黑 → 烧灼褐环 → 透明羽化边缘）
		const int sz = 128;
		var img = Godot.Image.CreateEmpty(sz, sz, false, Godot.Image.Format.Rgba8);
		float half = (sz - 1) * 0.5f;
		for (int y = 0; y < sz; y++)
		{
			for (int x = 0; x < sz; x++)
			{
				float nx = (x - half) / half;
				float ny = (y - half) / half;
				float r = MathF.Sqrt(nx * nx + ny * ny);
				float ang = MathF.Atan2(ny, nx);
				float jag = 0.08f * MathF.Sin(ang * 7f) + 0.05f * MathF.Cos(ang * 13f);
				float rn = r + jag;
				if (rn >= 1.0f)
				{
					img.SetPixel(x, y, new Color(0f, 0f, 0f, 0f));
					continue;
				}
				float core = Math.Clamp(1f - rn * 1.45f, 0f, 1f);
				float alpha = Math.Clamp(1f - rn * rn, 0f, 1f) * 0.76f;
				Color col = new Color(0.16f, 0.13f, 0.11f, alpha).Lerp(new Color(0.03f, 0.025f, 0.025f, alpha), core);
				img.SetPixel(x, y, col);
			}
		}
		var tex = ImageTexture.CreateFromImage(img);
		var quad = new PlaneMesh { Size = new Vector2(1f, 1f) };
		var mmi = new MultiMeshInstance3D
		{
			Name = name,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			MaterialOverride = new StandardMaterial3D
			{
				AlbedoTexture = tex,
				Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
				Roughness = 0.98f,
				DepthDrawMode = BaseMaterial3D.DepthDrawModeEnum.Disabled
			}
		};
		mmi.Multimesh = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = false,
			InstanceCount = capacity,
			VisibleInstanceCount = 0,
			Mesh = quad
		};
		AddChild(mmi);
		return mmi;
	}

	public void ResetAll()
	{
		_explosions.Clear();
		_meteors.Clear();
		_lightnings.Clear();
		_smokePuffs.Clear();
		_sparks.Clear();
		_debris.Clear();
		_smokeArcs.Clear();
		_scorchCraterRing.Clear();
		_permRubbleRing.Clear();
		_craterDirty = true;
		_rubbleDirty = true;
		_lightningFlashBoost = 0f;
		_grandCelebrationRemainSec = 0f;
		_celebrationFireworkAccum = 0f;
		_celebrationAnchors.Clear();
		for (int i = 0; i < _flashLights.Length; i++)
		{
			_flashLights[i].Duration = 0f;
			_flashLights[i].Light.Visible = false;
		}
	}

	/// <summary>
	/// 触发分类型物理演出（高空陨石弹道 / 锯齿闪电 / 地震碎石尘暴 / 毒雾翻滚团 / 烈焰爆炸 / 外星光柱）
	/// </summary>
	public void SpawnVisualEvent(DisasterVfxType type, float worldX, float worldZ, float groundY, float radius = 24f)
	{
		var pos = new Vector3(worldX, groundY, worldZ);

		if (type == DisasterVfxType.MeteorImpact)
		{
			// 真实高空陨石斜向坠落演出：从 320m 高空带灼热尾焰呼啸砸向地面，落地瞬间再引爆！
			float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
			Vector3 startPos = pos + new Vector3(MathF.Cos(ang) * 190f, 320f, MathF.Sin(ang) * 190f);
			_meteors.Add(new ActiveMeteor
			{
				StartPos = startPos,
				TargetPos = pos,
				Radius = MathF.Max(16f, radius),
				Age = 0f,
				FlightDuration = 0.78f + (float)_vfxRng.NextDouble() * 0.28f,
				TrailTimer = 0f
			});
			return;
		}

		if (type == DisasterVfxType.LightningArc)
		{
			SpawnJaggedLightning(pos, radius);
			return;
		}

		if (type == DisasterVfxType.ShockRing)
		{
			// 地震 / 泥石流 / 强风撕裂：真实震屏 + 滚滚土褐尘柱 + 30 块旋转抛飞碎石瓦砾，告别假蓝环！
			TriggerDistanceScaledShake(pos, baseIntensity: 2.3f, duration: 0.95f);
			TriggerFlashLight(pos + Vector3.Up * 6f, new Color(0.85f, 0.72f, 0.52f), peakEnergy: 4.5f, duration: 0.45f);
			SpawnDebrisBurst(pos, radius, count: 26, new Color(0.42f, 0.39f, 0.35f), new Color(0.28f, 0.25f, 0.22f));

			for (int i = 0; i < 10 && _smokePuffs.Count < 250; i++)
			{
				float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
				float radOff = (float)_vfxRng.NextDouble() * radius * 0.55f;
				_smokePuffs.Add(new ActiveSmokePuff
				{
					Pos = pos + new Vector3(MathF.Cos(ang) * radOff, 1.5f + i * 1.1f, MathF.Sin(ang) * radOff),
					Vel = new Vector3(MathF.Cos(ang) * 5.2f, 4.2f + (float)_vfxRng.NextDouble() * 4.5f, MathF.Sin(ang) * 5.2f),
					StartRadius = radius * (0.32f + (float)_vfxRng.NextDouble() * 0.18f),
					EndRadius = radius * (1.25f + (float)_vfxRng.NextDouble() * 0.35f),
					Age = 0f,
					Duration = 2.8f + (float)_vfxRng.NextDouble() * 1.4f,
					Seed = (float)_vfxRng.NextDouble() * 100f,
					FireBounce = 0f,
					Tint = new Color(0.54f, 0.48f, 0.40f),
					UseVolumetricTint = true
				});
			}
			return;
		}

		if (type == DisasterVfxType.ToxicPlume)
		{
			// 暴风雪阵风 / 酸雨毒雾爆发 / 氯气涌浪：厚重柔和贴地翻滚云浪
			for (int i = 0; i < 9 && _smokePuffs.Count < 250; i++)
			{
				float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
				float radOff = (float)_vfxRng.NextDouble() * radius * 0.5f;
				_smokePuffs.Add(new ActiveSmokePuff
				{
					Pos = pos + new Vector3(MathF.Cos(ang) * radOff, 2.2f + i * 0.9f, MathF.Sin(ang) * radOff),
					Vel = new Vector3(MathF.Cos(ang) * 4.5f - 2.0f, 2.2f + (float)_vfxRng.NextDouble() * 2.0f, MathF.Sin(ang) * 4.5f),
					StartRadius = radius * 0.42f,
					EndRadius = radius * 1.45f,
					Age = 0f,
					Duration = 3.2f + (float)_vfxRng.NextDouble() * 1.6f,
					Seed = (float)_vfxRng.NextDouble() * 100f,
					FireBounce = 0f,
					Tint = Colors.White, // 渲染时自动叠乘本局网格异变主题色
					UseVolumetricTint = true
				});
			}
			return;
		}

		// BombExplosion / OrbitalBeam
		bool isOrbital = type == DisasterVfxType.OrbitalBeam;
		TriggerDistanceScaledShake(pos, isOrbital ? 2.1f : 1.75f, isOrbital ? 0.95f : 0.72f);

		_explosions.Add(new ActiveExplosion
		{
			Pos = pos,
			Radius = MathF.Max(10f, radius),
			Age = 0f,
			Duration = isOrbital ? 2.2f : 1.85f,
			Seed = (float)_vfxRng.NextDouble() * 100f,
			Kind = type
		});

		TriggerFlashLight(
			pos + Vector3.Up * (isOrbital ? 16f : 7f),
			isOrbital ? new Color(0.45f, 0.85f, 1.0f) : new Color(1.0f, 0.56f, 0.16f),
			peakEnergy: isOrbital ? 14f : 11f,
			duration: isOrbital ? 1.35f : 0.75f);

		int sparkCount = isOrbital ? 28 : 24;
		for (int i = 0; i < sparkCount && _sparks.Count < 760; i++)
		{
			float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
			float horizSpeed = (12f + (float)_vfxRng.NextDouble() * 26f) * (radius / 22f);
			float upSpeed = 10f + (float)_vfxRng.NextDouble() * 22f;
			_sparks.Add(new ActiveSpark
			{
				Pos = pos + new Vector3(0f, 1.4f, 0f),
				Vel = new Vector3(MathF.Cos(ang) * horizSpeed, upSpeed, MathF.Sin(ang) * horizSpeed),
				Age = 0f,
				Duration = 0.75f + (float)_vfxRng.NextDouble() * 0.95f,
				Scale = 0.75f + (float)_vfxRng.NextDouble() * 0.9f,
				IsPlasma = isOrbital
			});
		}

		if (!isOrbital)
		{
			SpawnDebrisBurst(pos, radius * 0.75f, count: 14, new Color(0.24f, 0.22f, 0.20f), new Color(0.45f, 0.36f, 0.28f));
			StampPermanentCrater(pos, radius);
		}
		SpawnSkySmokeArc(pos, radius);

		for (int i = 0; i < 6 && _smokePuffs.Count < 245; i++)
		{
			float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
			float radOff = (float)_vfxRng.NextDouble() * radius * 0.32f;
			_smokePuffs.Add(new ActiveSmokePuff
			{
				Pos = pos + new Vector3(MathF.Cos(ang) * radOff, 2f + i * 1.6f, MathF.Sin(ang) * radOff),
				Vel = new Vector3(MathF.Cos(ang) * 2.5f - 2.2f, 5.5f + i * 1.3f, MathF.Sin(ang) * 2.5f - 1.1f),
				StartRadius = radius * (0.35f + i * 0.06f),
				EndRadius = radius * (1.15f + i * 0.14f),
				Age = 0f,
				Duration = 2.6f + (float)_vfxRng.NextDouble() * 1.4f,
				Seed = (float)_vfxRng.NextDouble() * 100f,
				FireBounce = isOrbital ? 0.25f : 0.85f,
				UseVolumetricTint = false
			});
		}
	}

	private void SpawnJaggedLightning(Vector3 hitPos, float radius)
	{
		const int mainSegs = 12;
		const int branchSegs = 5;
		var starts = new Vector3[mainSegs + branchSegs];
		var ends = new Vector3[mainSegs + branchSegs];
		var thicks = new float[mainSegs + branchSegs];

		Vector3 topPos = hitPos + new Vector3(
			(float)(_vfxRng.NextDouble() * 2 - 1) * 48f,
			235f,
			(float)(_vfxRng.NextDouble() * 2 - 1) * 48f);

		Vector3 prev = topPos;
		Vector3 branchOrigin = topPos;
		for (int i = 0; i < mainSegs; i++)
		{
			float t = (i + 1) / (float)mainSegs;
			Vector3 target = topPos.Lerp(hitPos, t);
			if (i < mainSegs - 1)
			{
				float jitter = (1f - t * 0.45f) * 14f;
				target.X += (float)(_vfxRng.NextDouble() * 2 - 1) * jitter;
				target.Z += (float)(_vfxRng.NextDouble() * 2 - 1) * jitter;
			}
			starts[i] = prev;
			ends[i] = target;
			thicks[i] = Mathf.Lerp(2.1f, 1.05f, t);
			if (i == 4) branchOrigin = target;
			prev = target;
		}

		// 侧面自然分叉闪电枝
		Vector3 bPrev = branchOrigin;
		Vector3 bDir = new((float)(_vfxRng.NextDouble() * 2 - 1) * 18f, -24f, (float)(_vfxRng.NextDouble() * 2 - 1) * 18f);
		for (int b = 0; b < branchSegs; b++)
		{
			Vector3 bNext = bPrev + bDir + new Vector3(
				(float)(_vfxRng.NextDouble() * 2 - 1) * 10f,
				-4f,
				(float)(_vfxRng.NextDouble() * 2 - 1) * 10f);
			starts[mainSegs + b] = bPrev;
			ends[mainSegs + b] = bNext;
			thicks[mainSegs + b] = Mathf.Lerp(1.0f, 0.35f, b / (float)branchSegs);
			bPrev = bNext;
		}

		_lightnings.Add(new ActiveLightning
		{
			SegmentStarts = starts,
			SegmentEnds = ends,
			Thicknesses = thicks,
			Age = 0f,
			Duration = 0.34f
		});

		_lightningFlashBoost = MathF.Max(_lightningFlashBoost, 1.0f);
		TriggerDistanceScaledShake(hitPos, 1.25f, 0.42f);
		TriggerFlashLight(hitPos + Vector3.Up * 22f, new Color(0.68f, 0.86f, 1.0f), peakEnergy: 18f, duration: 0.38f);

		for (int i = 0; i < 18 && _sparks.Count < 760; i++)
		{
			float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
			float spd = 10f + (float)_vfxRng.NextDouble() * 22f;
			_sparks.Add(new ActiveSpark
			{
				Pos = hitPos + Vector3.Up * 1.2f,
				Vel = new Vector3(MathF.Cos(ang) * spd, 8f + (float)_vfxRng.NextDouble() * 14f, MathF.Sin(ang) * spd),
				Age = 0f,
				Duration = 0.55f + (float)_vfxRng.NextDouble() * 0.5f,
				Scale = 0.65f + (float)_vfxRng.NextDouble() * 0.6f,
				IsPlasma = true
			});
		}
	}

	private void SpawnDebrisBurst(Vector3 pos, float radius, int count, Color c1, Color c2)
	{
		for (int i = 0; i < count && _debris.Count < 310; i++)
		{
			float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
			float spd = 7f + (float)_vfxRng.NextDouble() * 19f;
			float up = 10f + (float)_vfxRng.NextDouble() * 20f;
			float s = 0.55f + (float)_vfxRng.NextDouble() * 1.35f;
			_debris.Add(new ActiveDebris
			{
				Pos = pos + new Vector3(MathF.Cos(ang) * 2.5f, 1.0f, MathF.Sin(ang) * 2.5f),
				Vel = new Vector3(MathF.Cos(ang) * spd, up, MathF.Sin(ang) * spd),
				Rot = new Vector3((float)_vfxRng.NextDouble() * 6f, (float)_vfxRng.NextDouble() * 6f, (float)_vfxRng.NextDouble() * 6f),
				AngVel = new Vector3((float)(_vfxRng.NextDouble() * 2 - 1) * 9f, (float)(_vfxRng.NextDouble() * 2 - 1) * 9f, (float)(_vfxRng.NextDouble() * 2 - 1) * 9f),
				Scale = new Vector3(s, s * (0.5f + (float)_vfxRng.NextDouble() * 0.7f), s * (0.6f + (float)_vfxRng.NextDouble() * 0.6f)),
				Color = c1.Lerp(c2, (float)_vfxRng.NextDouble()),
				Age = 0f,
				Duration = 1.6f + (float)_vfxRng.NextDouble() * 1.4f
			});
		}
	}

	private void StampPermanentCrater(Vector3 pos, float radius)
	{
		float yaw = (float)(_vfxRng.NextDouble() * Math.PI * 2);
		float diam = Math.Clamp(radius * 0.92f, 8.0f, 34.0f);
		var basis = Basis.FromEuler(new Vector3(0f, yaw, 0f)).Scaled(new Vector3(diam, 1f, diam));
		_scorchCraterRing.Push(new Transform3D(basis, new Vector3(pos.X, pos.Y + 0.14f, pos.Z)));
		_craterDirty = true;

		// 同步向永久碎瓦砾池写入 4 块焦黑碎石（总上限 400 循环覆盖，零帧率泄漏）
		for (int i = 0; i < 4; i++)
		{
			float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
			float dist = diam * (0.28f + (float)_vfxRng.NextDouble() * 0.35f);
			float sx = 0.75f + (float)_vfxRng.NextDouble() * 1.4f;
			var rb = Basis.FromEuler(new Vector3(
				(float)_vfxRng.NextDouble() * 0.6f,
				(float)_vfxRng.NextDouble() * 6.28f,
				(float)_vfxRng.NextDouble() * 0.6f)).Scaled(new Vector3(sx, sx * 0.55f, sx * 0.85f));
			Color rc = new Color(0.18f, 0.16f, 0.15f).Lerp(new Color(0.38f, 0.34f, 0.30f), (float)_vfxRng.NextDouble());
			_permRubbleRing.Push(new RubbleStamp
			{
				Transform = new Transform3D(rb, new Vector3(pos.X + MathF.Cos(ang) * dist, pos.Y + sx * 0.16f, pos.Z + MathF.Sin(ang) * dist)),
				Color = rc
			});
		}
		_rubbleDirty = true;
	}

	private void SpawnSkySmokeArc(Vector3 targetPos, float radius)
	{
		if (_smokeArcs.Count >= MiniatureBattlefieldConfig.MaxSkySmokeArcTrails)
			_smokeArcs.RemoveAt(0);
		float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
		float span = Math.Clamp(radius * 4.5f + 75f, 85f, 185f);
		Vector3 start = targetPos + new Vector3(MathF.Cos(ang) * span, 72f + (float)_vfxRng.NextDouble() * 35f, MathF.Sin(ang) * span);
		Vector3 ctrl = start.Lerp(targetPos, 0.5f) + Vector3.Up * (55f + (float)_vfxRng.NextDouble() * 35f);
		_smokeArcs.Add(new SkySmokeArc
		{
			Start = start,
			Control = ctrl,
			End = targetPos + Vector3.Up * 3.0f,
			Age = 0f,
			Duration = 4.2f + (float)_vfxRng.NextDouble() * 2.0f,
			Width = 1.25f + (float)_vfxRng.NextDouble() * 0.85f
		});
	}

	private void UpdatePermanentBattlefieldLayers(float deltaSec)
	{
		if (_craterDirty)
		{
			_craterDirty = false;
			var mm = _scorchCraterMmi.Multimesh;
			int n = _scorchCraterRing.Count;
			for (int i = 0; i < n; i++)
				mm.SetInstanceTransform(i, _scorchCraterRing[i]);
			mm.VisibleInstanceCount = n;
		}

		if (_rubbleDirty)
		{
			_rubbleDirty = false;
			var mm = _permRubbleMmi.Multimesh;
			int n = _permRubbleRing.Count;
			for (int i = 0; i < n; i++)
			{
				var item = _permRubbleRing[i];
				mm.SetInstanceTransform(i, item.Transform);
				mm.SetInstanceColor(i, item.Color);
			}
			mm.VisibleInstanceCount = n;
		}

		var arcMm = _smokeArcMmi.Multimesh;
		int arcIdx = 0;
		const int segs = 12;
		for (int i = _smokeArcs.Count - 1; i >= 0; i--)
		{
			var a = _smokeArcs[i];
			a.Age += deltaSec;
			if (a.Age >= a.Duration)
			{
				_smokeArcs.RemoveAt(i);
				continue;
			}
			_smokeArcs[i] = a;

			float u = a.Age / a.Duration;
			float alpha = u < 0.12f ? (u / 0.12f) : (1f - (u - 0.12f) / 0.88f);
			Color arcCol = new(0.95f, 0.96f, 0.98f, Math.Clamp(alpha * 0.72f, 0f, 0.72f));

			Vector3 prev = a.Start;
			for (int s = 1; s <= segs && arcIdx < arcMm.InstanceCount; s++)
			{
				float t = s / (float)segs;
				float inv = 1f - t;
				Vector3 p = inv * inv * a.Start + 2f * inv * t * a.Control + t * t * a.End;
				Vector3 delta = p - prev;
				float len = delta.Length();
				if (len > 0.1f)
				{
					Vector3 dir = delta / len;
					Vector3 up = MathF.Abs(dir.Y) > 0.95f ? Vector3.Right : Vector3.Up;
					Vector3 right = dir.Cross(up).Normalized();
					Vector3 orthoUp = right.Cross(dir).Normalized();
					float th = a.Width * (0.65f + (1f - t) * 0.85f + u * 1.15f);
					var basis = new Basis(right, orthoUp, -dir).Scaled(new Vector3(th, th, len * 1.05f));
					arcMm.SetInstanceTransform(arcIdx, new Transform3D(basis, (prev + p) * 0.5f));
					arcMm.SetInstanceColor(arcIdx++, arcCol);
				}
				prev = p;
			}
		}
		arcMm.VisibleInstanceCount = arcIdx;
	}

	private void TriggerDistanceScaledShake(Vector3 worldPos, float baseIntensity, float duration)
	{
		if (_camera == null) return;
		float dist = _camera.FocusTarget.DistanceTo(worldPos);
		float falloff = Math.Clamp(1.15f - dist / 460f, 0.25f, 1.0f);
		_camera.AddShake(baseIntensity * falloff, duration);
	}

	private void TriggerFlashLight(Vector3 pos, Color color, float peakEnergy, float duration)
	{
		int best = 0;
		float bestRemain = float.MaxValue;
		for (int i = 0; i < _flashLights.Length; i++)
		{
			float rem = _flashLights[i].Duration - _flashLights[i].Age;
			if (rem <= 0f) { best = i; break; }
			if (rem < bestRemain) { bestRemain = rem; best = i; }
		}

		_flashLights[best].Light.GlobalPosition = pos;
		_flashLights[best].Light.LightColor = color;
		_flashLights[best].Light.LightEnergy = peakEnergy;
		_flashLights[best].Light.Visible = true;
		_flashLights[best].Age = 0f;
		_flashLights[best].Duration = duration;
		_flashLights[best].PeakEnergy = peakEnergy;
	}

	/// <summary>
	/// 触发一次线索攻克礼花彩带绽放，或启动全城大捷多波次 3D 烟花雨演出（复用现有辉光星火与彩屑池，零改 Shader！）
	/// </summary>
	public void SpawnCelebrationSalute(Vector3 worldGroundPos, bool isGrandVictory)
	{
		Vector3 burstCenter = worldGroundPos + Vector3.Up * (isGrandVictory ? 40f : 22f);
		Color[] palette = isGrandVictory
			? new[]
			{
				new Color(1.0f, 0.86f, 0.24f),
				new Color(0.26f, 0.95f, 0.68f),
				new Color(0.32f, 0.82f, 1.00f),
				new Color(1.00f, 0.46f, 0.66f),
				new Color(1.00f, 0.62f, 0.24f)
			}
			: new[]
			{
				new Color(0.30f, 0.90f, 1.00f),
				new Color(1.00f, 0.84f, 0.28f),
				new Color(0.32f, 0.92f, 0.56f)
			};

		Color flashCol = palette[_vfxRng.Next(palette.Length)];
		TriggerFlashLight(burstCenter, flashCol, peakEnergy: isGrandVictory ? 6.0f : 3.6f, duration: 0.72f);

		// 1) 高空径向绽放烟花星火球
		int sparkCount = isGrandVictory ? 68 : 44;
		for (int i = 0; i < sparkCount && _sparks.Count < 760; i++)
		{
			float theta = (float)(_vfxRng.NextDouble() * Math.PI * 2.0);
			float phi = MathF.Acos(1f - 2f * (float)_vfxRng.NextDouble());
			float speed = (isGrandVictory ? 20f : 14f) * (0.65f + (float)_vfxRng.NextDouble() * 0.55f);
			var dir = new Vector3(
				MathF.Sin(phi) * MathF.Cos(theta),
				MathF.Cos(phi) * 0.9f + 0.15f,
				MathF.Sin(phi) * MathF.Sin(theta));
			_sparks.Add(new ActiveSpark
			{
				Pos = burstCenter,
				Vel = dir * speed,
				Age = 0f,
				Duration = (isGrandVictory ? 1.65f : 1.15f) + (float)_vfxRng.NextDouble() * 0.75f,
				Scale = (isGrandVictory ? 1.45f : 1.15f) * (0.7f + (float)_vfxRng.NextDouble() * 0.6f),
				IsPlasma = (i % 2 == 0)
			});
		}

		// 2) 彩色旋转飘落彩带纸屑
		int confettiCount = isGrandVictory ? 54 : 36;
		for (int i = 0; i < confettiCount && _debris.Count < 310; i++)
		{
			float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2.0);
			float spread = (float)_vfxRng.NextDouble() * (isGrandVictory ? 26f : 14f);
			var col = palette[i % palette.Length];
			_debris.Add(new ActiveDebris
			{
				Pos = burstCenter + new Vector3(MathF.Cos(ang) * spread * 0.4f, (float)_vfxRng.NextDouble() * 6f, MathF.Sin(ang) * spread * 0.4f),
				Vel = new Vector3(MathF.Cos(ang) * (5f + (float)_vfxRng.NextDouble() * 12f), 5f + (float)_vfxRng.NextDouble() * 12f, MathF.Sin(ang) * (5f + (float)_vfxRng.NextDouble() * 12f)),
				Rot = new Vector3((float)_vfxRng.NextDouble() * 6f, (float)_vfxRng.NextDouble() * 6f, (float)_vfxRng.NextDouble() * 6f),
				AngVel = new Vector3((float)(_vfxRng.NextDouble() * 8 - 4), (float)(_vfxRng.NextDouble() * 8 - 4), (float)(_vfxRng.NextDouble() * 8 - 4)),
				Scale = new Vector3(1.15f, 0.24f, 0.68f) * (isGrandVictory ? 1.25f : 1.0f),
				Color = col,
				Age = 0f,
				Duration = (isGrandVictory ? 3.8f : 2.8f) + (float)_vfxRng.NextDouble() * 1.6f
			});
		}
	}

	/// <summary>
	/// 开启持续多波次全城大捷烟花秀（覆盖资料馆、广场、医院、超市、北山、停机坪上方高空）
	/// </summary>
	public void StartGrandCelebrationShow(CityLayout layout, float durationSec = 18.0f)
	{
		_grandCelebrationRemainSec = MathF.Max(_grandCelebrationRemainSec, durationSec);
		_celebrationFireworkAccum = 0f;
		_celebrationAnchors.Clear();
		_celebrationAnchors.Add(new Vector3(layout.LibraryPoint.X, layout.SampleTerrainHeight(layout.LibraryPoint.X, layout.LibraryPoint.Z), layout.LibraryPoint.Z));
		_celebrationAnchors.Add(new Vector3(layout.CenterSquarePoint.X, layout.SampleTerrainHeight(layout.CenterSquarePoint.X, layout.CenterSquarePoint.Z), layout.CenterSquarePoint.Z));
		_celebrationAnchors.Add(new Vector3(layout.HospitalPoint.X, layout.SampleTerrainHeight(layout.HospitalPoint.X, layout.HospitalPoint.Z), layout.HospitalPoint.Z));
		_celebrationAnchors.Add(new Vector3(layout.SupermarketPoint.X, layout.SampleTerrainHeight(layout.SupermarketPoint.X, layout.SupermarketPoint.Z), layout.SupermarketPoint.Z));
		_celebrationAnchors.Add(new Vector3(0f, layout.SampleTerrainHeight(0f, layout.SafeZoneZ - 24f), layout.SafeZoneZ - 24f));
		_celebrationAnchors.Add(new Vector3(layout.HelipadPoint.X, layout.HelipadBaseY, layout.HelipadPoint.Z));

		// 开场双发齐鸣，立刻点燃全城欢庆氛围！
		SpawnCelebrationSalute(_celebrationAnchors[1], isGrandVictory: true);
		SpawnCelebrationSalute(_celebrationAnchors[0], isGrandVictory: true);
	}

	/// <summary>
	/// 怪兽从东南海湾破水登岸时触发白色水花浪圈（复用现有辉光水珠与白色浪花片池，零新增 Shader）
	/// </summary>
	public void SpawnWaterSplashRing(Vector3 worldGroundPos, float radius = 26f)
	{
		Vector3 center = worldGroundPos + Vector3.Up * 0.8f;
		TriggerFlashLight(center + Vector3.Up * 6f, new Color(0.72f, 0.94f, 1.0f), peakEnergy: 4.2f, duration: 0.55f);

		const int dropletCount = 46;
		for (int i = 0; i < dropletCount && _sparks.Count < 760; i++)
		{
			float ang = (float)(i / (double)dropletCount * Math.PI * 2.0 + _vfxRng.NextDouble() * 0.14);
			float r = radius * (0.35f + (float)_vfxRng.NextDouble() * 0.35f);
			float outSpeed = 8f + (float)_vfxRng.NextDouble() * 14f;
			float upSpeed = 12f + (float)_vfxRng.NextDouble() * 16f;
			_sparks.Add(new ActiveSpark
			{
				Pos = center + new Vector3(MathF.Cos(ang) * r, 0.5f, MathF.Sin(ang) * r),
				Vel = new Vector3(MathF.Cos(ang) * outSpeed, upSpeed, MathF.Sin(ang) * outSpeed),
				Age = 0f,
				Duration = 0.85f + (float)_vfxRng.NextDouble() * 0.55f,
				Scale = 1.05f + (float)_vfxRng.NextDouble() * 0.8f,
				IsPlasma = true
			});
		}

		const int foamCount = 28;
		Color whiteFoam = new(0.95f, 0.99f, 1.0f);
		Color cyanSpray = new(0.68f, 0.90f, 0.96f);
		for (int i = 0; i < foamCount && _debris.Count < 310; i++)
		{
			float ang = (float)(i / (double)foamCount * Math.PI * 2.0);
			float r = radius * (0.45f + (float)_vfxRng.NextDouble() * 0.28f);
			float outSpeed = 6f + (float)_vfxRng.NextDouble() * 9f;
			_debris.Add(new ActiveDebris
			{
				Pos = center + new Vector3(MathF.Cos(ang) * r, 0.6f, MathF.Sin(ang) * r),
				Vel = new Vector3(MathF.Cos(ang) * outSpeed, 5f + (float)_vfxRng.NextDouble() * 8f, MathF.Sin(ang) * outSpeed),
				Rot = new Vector3(0f, ang, 0f),
				AngVel = new Vector3(2f, 3f, 2f),
				Scale = new Vector3(2.8f, 0.55f, 1.6f),
				Color = i % 2 == 0 ? whiteFoam : cyanSpray,
				Age = 0f,
				Duration = 1.35f + (float)_vfxRng.NextDouble() * 0.6f
			});
		}
	}

	/// <summary>
	/// 全灾种 7 大演出家族一次性登场/满破拦截 3D 特效（复用现有弹坑/碎瓦砾/白烟弧线/闪电/毒云池，--cloud-cpu-lite 自动跳过高密粒子）
	/// </summary>
	public void PlayOnsetFamilyBurst(SimulationEngine engine, DisasterOnsetPlan plan, bool cloudCpuLite)
	{
		if (cloudCpuLite) return; // 轻量渲染模式保留运镜、标题带与核心水位/覆雪变色

		var layout = engine.Layout;
		Vector3 focus = new(plan.FocusX, layout.SampleTerrainHeight(plan.FocusX, plan.FocusZ), plan.FocusZ);

		if (plan.IsMitigated)
		{
			// 4s 满破拦截逆转：蓝金高空拦截礼花 + 清澈冲击波
			SpawnCelebrationSalute(focus + Vector3.Up * 12f, isGrandVictory: false);
			SpawnVisualEvent(DisasterVfxType.OrbitalBeam, focus.X, focus.Z, focus.Y, 26f);
			return;
		}

		switch (plan.Family)
		{
			case DisasterOnsetFamily.TsunamiFlood:
				SpawnWaterSplashRing(new Vector3(focus.X, MathF.Max(focus.Y, CityLayout.SeaLevelBaseY), focus.Z), 44f);
				SpawnVisualEvent(DisasterVfxType.ShockRing, focus.X, focus.Z, CityLayout.SeaLevelBaseY, 36f);
				break;

			case DisasterOnsetFamily.BlizzardFreeze:
				SpawnVisualEvent(DisasterVfxType.ToxicPlume, 0f, -layout.HalfSize * 0.18f, layout.SampleTerrainHeight(0f, -layout.HalfSize * 0.18f), 42f);
				SpawnVisualEvent(DisasterVfxType.ToxicPlume, 0f, 10f, layout.SampleTerrainHeight(0f, 10f), 38f);
				break;

			case DisasterOnsetFamily.QuakeRift:
				// 主街连续炸开 5 座永久焦坑/碎瓦砾/受光黑烟 + 北山滚石
				for (int i = -2; i <= 2; i++)
				{
					float qx = layout.CenterSquarePoint.X + i * 26f;
					float qz = layout.CenterSquarePoint.Z + (i % 2 == 0 ? 6f : -8f);
					float qy = layout.SampleTerrainHeight(qx, qz);
					SpawnVisualEvent(DisasterVfxType.BombExplosion, qx, qz, qy, 18f);
				}
				SpawnDebrisBurst(new Vector3(0f, layout.SampleTerrainHeight(0f, -layout.HalfSize * 0.45f) + 8f, -layout.HalfSize * 0.45f), 28f, 22, new Color(0.45f, 0.38f, 0.32f), new Color(0.28f, 0.24f, 0.20f));
				break;

			case DisasterOnsetFamily.MeteorVolcanoBomb:
				// 天际划下 4 条白烟弧线弹道砸落 HDR 火核 + 永久弹坑
				for (int i = 0; i < 4; i++)
				{
					float ang = i * 1.57f + 0.4f;
					float mx = MathF.Cos(ang) * 58f;
					float mz = layout.UrbanCenterZ + MathF.Sin(ang) * 48f;
					SpawnVisualEvent(DisasterVfxType.MeteorImpact, mx, mz, layout.SampleTerrainHeight(mx, mz), 26f);
				}
				break;

			case DisasterOnsetFamily.StormEmpAlien:
				// 东北铁塔 -> 广场连劈 3 道紫白巨雷 + 电磁脉冲环
				SpawnJaggedLightning(new Vector3(layout.HelipadPoint.X * 0.7f, layout.SampleTerrainHeight(layout.HelipadPoint.X * 0.7f, layout.HelipadPoint.Z * 0.7f), layout.HelipadPoint.Z * 0.7f), 32f);
				SpawnJaggedLightning(focus, 28f);
				SpawnJaggedLightning(new Vector3(layout.CenterSquarePoint.X, layout.SampleTerrainHeight(layout.CenterSquarePoint.X, layout.CenterSquarePoint.Z), layout.CenterSquarePoint.Z), 26f);
				break;

			case DisasterOnsetFamily.PlagueToxicSpore:
				SpawnVisualEvent(DisasterVfxType.ToxicPlume, focus.X, focus.Z, focus.Y, 34f);
				SpawnVisualEvent(DisasterVfxType.ToxicPlume, focus.X + 20f, focus.Z + 12f, layout.SampleTerrainHeight(focus.X + 20f, focus.Z + 12f), 28f);
				break;

			case DisasterOnsetFamily.KaijuInvasion:
				if (plan.KaijuArchetype == KaijuArchetypeId.BreathTitan)
					SpawnWaterSplashRing(new Vector3(focus.X, MathF.Max(focus.Y, CityLayout.SeaLevelBaseY), focus.Z), 40f);
				else if (plan.KaijuArchetype == KaijuArchetypeId.SkySovereign)
				{
					SpawnSkySmokeArc(focus + Vector3.Left * 12f, 24f);
					SpawnSkySmokeArc(focus + Vector3.Right * 12f, 24f);
				}
				else if (plan.KaijuArchetype == KaijuArchetypeId.SubterraneanWorm)
				{
					StampPermanentCrater(focus, 32f);
					SpawnVisualEvent(DisasterVfxType.BombExplosion, focus.X, focus.Z, focus.Y, 24f);
				}
				else if (plan.KaijuArchetype == KaijuArchetypeId.BroodMatriarch)
				{
					SpawnVisualEvent(DisasterVfxType.ToxicPlume, focus.X, focus.Z, focus.Y, 30f);
				}
				else
				{
					SpawnVisualEvent(DisasterVfxType.ShockRing, focus.X, focus.Z, focus.Y, 30f);
				}
				break;
		}
	}

	public void Sync(SimulationEngine engine, float deltaSec)
	{
		_clock += deltaSec;
		_lightningFlashBoost = MathF.Max(0f, _lightningFlashBoost - deltaSec * 4.5f);
		var grid = engine.Grid;
		var layout = engine.Layout;

		// 1. 消费模拟层推送的瞬时灾害演出事件
		if (grid.PendingVfxEvents.Count > 0)
		{
			for (int i = 0; i < grid.PendingVfxEvents.Count; i++)
			{
				var ev = grid.PendingVfxEvents[i];
				float gy = layout.SampleTerrainHeight(ev.X, ev.Z);
				SpawnVisualEvent(ev.Type, ev.X, ev.Z, gy, ev.Radius);
			}
			grid.PendingVfxEvents.Clear();
		}

		// 2. 实时演进全场景电影级大气、天空、日光色温与空气雾
		SyncAtmosphere(engine, deltaSec);

		// 3. 渲染火场、翻滚黑烟、体积感柔和灾害云海（暴雪/毒云/尘霾）与 175m 龙卷风漏斗柱
		SyncFireSmokeAndVolumetricClouds(engine, grid, layout, deltaSec);

		// 3.5 全城大捷烟花秀定时连发
		if (_grandCelebrationRemainSec > 0f && _celebrationAnchors.Count > 0)
		{
			_grandCelebrationRemainSec = MathF.Max(0f, _grandCelebrationRemainSec - deltaSec);
			_celebrationFireworkAccum += deltaSec;
			if (_celebrationFireworkAccum >= 0.72f)
			{
				_celebrationFireworkAccum = 0f;
				var anchor = _celebrationAnchors[_vfxRng.Next(_celebrationAnchors.Count)];
				var jitter = new Vector3((float)(_vfxRng.NextDouble() * 44 - 22), 0f, (float)(_vfxRng.NextDouble() * 44 - 22));
				SpawnCelebrationSalute(anchor + jitter, isGrandVictory: true);
			}
		}

		// 4. 渲染高空斜坠陨石弹道、爆炸火球、外星通天光柱、锯齿闪电、物理碎石与 3D 空间天气降水
		UpdateMeteorsExplosionsAndBeams(deltaSec);
		UpdateLightnings(deltaSec);
		UpdateSparks(deltaSec);
		UpdateDebris(engine, deltaSec);
		UpdatePermanentBattlefieldLayers(deltaSec);
		UpdateWeatherPrecipitation(engine, deltaSec);
		UpdateFlashLights(deltaSec);
	}

	private void SyncAtmosphere(SimulationEngine engine, float dt)
	{
		if (_worldEnv?.Environment == null && _sunLight == null) return;

		// V2-A 灾前默认采用温暖日落桃金/沙褐摄影棚（暖琥珀斜阳 + 暖紫灰柔和阴影），随着临近灾爆平滑过渡至对应灾种影棚氛围
		Color tgtSkyTop = new(MiniatureBattlefieldConfig.DefaultStudioBg.R, MiniatureBattlefieldConfig.DefaultStudioBg.G, MiniatureBattlefieldConfig.DefaultStudioBg.B);
		Color tgtSkyHor = tgtSkyTop;
		Color tgtFogCol = tgtSkyTop;
		float tgtFogDen = MiniatureBattlefieldConfig.DefaultStudioFogDensity;
		Color tgtSunCol = new(MiniatureBattlefieldConfig.DefaultStudioSunColor.R, MiniatureBattlefieldConfig.DefaultStudioSunColor.G, MiniatureBattlefieldConfig.DefaultStudioSunColor.B);
		Color tgtAmbCol = new(MiniatureBattlefieldConfig.DefaultStudioAmbientColor.R, MiniatureBattlefieldConfig.DefaultStudioAmbientColor.G, MiniatureBattlefieldConfig.DefaultStudioAmbientColor.B);
		float tgtSunE = MiniatureBattlefieldConfig.DefaultStudioSunEnergy;
		float tgtAmbE = MiniatureBattlefieldConfig.DefaultStudioAmbientEnergy;

		// 根据距离爆发的倒计时平滑过渡“温暖日落桃金 → 灾变前兆冷/暗/红 → 正式爆发”的氛围强度 [0, 1]
		float severity = 0f;
		if (engine.EndState != SimulationEndState.DisasterAvertedVictory)
		{
			if (engine.RemainingCountdownHours <= 0f)
				severity = 1.0f;
			else if (engine.RemainingCountdownHours < 10.0f)
				severity = Math.Clamp((10.0f - engine.RemainingCountdownHours) / 10.0f * 0.62f, 0f, 0.62f);
		}

		if (severity > 0.01f)
		{
			// 识别本局主导灾变的真实气候基调
			ProceduralDisasterModule? primaryProc = null;
			bool hasFire = false, hasPlague = false, hasAlien = false, hasWar = false, hasZombie = false;
			for (int i = 0; i < engine.Disasters.Count; i++)
			{
				var d = engine.Disasters[i];
				if (d is ProceduralDisasterModule pm && primaryProc == null) primaryProc = pm;
				else if (d is FireDisasterModule) hasFire = true;
				else if (d is PlagueDisasterModule) hasPlague = true;
				else if (d is AlienInvasionModule) hasAlien = true;
				else if (d is WarBombingModule) hasWar = true;
				else if (d is ZombieDisasterModule) hasZombie = true;
			}

			Color disSkyTop = new(0.24f, 0.22f, 0.24f);
			Color disSkyHor = new(0.42f, 0.34f, 0.28f);
			Color disFogCol = new(0.38f, 0.34f, 0.34f);
			float disFogDen = 0.00105f;
			Color disSunCol = new(0.95f, 0.72f, 0.52f);
			Color disAmbCol = new(0.58f, 0.54f, 0.58f);
			float disSunE = 0.78f;
			float disAmbE = 0.56f;

			if (primaryProc != null)
			{
				var pr = primaryProc.Profile;
				if (IsSandstormDisasterName(pr.Name))
				{
					// 沙尘暴 / 黑风暴：电影级昏黄琥珀沙尘风暴摄影棚 + 浓黄沙雾
					disSkyTop = new(0.48f, 0.34f, 0.19f);
					disSkyHor = new(0.78f, 0.58f, 0.31f);
					disFogCol = new(0.74f, 0.54f, 0.28f);
					disFogDen = 0.00205f;
					disSunCol = new(1.00f, 0.78f, 0.44f);
					disAmbCol = new(0.68f, 0.52f, 0.32f);
					disSunE = 0.86f;
					disAmbE = 0.66f;
				}
				else if ((pr.ThermalExtreme >= 0.45f && pr.FireHeat < 0.35f) || IsBlizzardDisasterName(pr.Name))
				{
					// 极寒暴风雪：冷蓝冰灰摄影棚 + 柔和冷白日光
					disSkyTop = new(0.52f, 0.62f, 0.74f);
					disSkyHor = new(0.68f, 0.77f, 0.86f);
					disFogCol = new(0.68f, 0.77f, 0.86f);
					disFogDen = 0.00175f;
					disSunCol = new(0.86f, 0.93f, 1.0f);
					disAmbCol = new(0.64f, 0.72f, 0.84f);
					disSunE = 0.72f;
					disAmbE = 0.78f;
				}
				else if (IsTsunamiDisasterName(pr.Name))
				{
					// 超级海啸 / 沿海倒灌：阴沉青灰风暴海洋摄影棚 + 湿重海雾
					disSkyTop = new(0.16f, 0.24f, 0.30f);
					disSkyHor = new(0.30f, 0.42f, 0.48f);
					disFogCol = new(0.28f, 0.38f, 0.44f);
					disFogDen = 0.00155f;
					disSunCol = new(0.76f, 0.88f, 0.94f);
					disAmbCol = new(0.46f, 0.56f, 0.64f);
					disSunE = 0.68f;
					disAmbE = 0.62f;
				}
				else if (pr.FireHeat >= 0.55f || (pr.ThermalExtreme >= 0.6f && pr.FireHeat >= 0.35f))
				{
					// 火山熔岩 / 陨石火海 / 酷热热穹顶：烟红暗琥珀摄影棚
					disSkyTop = new(0.34f, 0.16f, 0.14f);
					disSkyHor = new(0.58f, 0.28f, 0.20f);
					disFogCol = new(0.48f, 0.25f, 0.20f);
					disFogDen = 0.00125f;
					disSunCol = new(1.0f, 0.58f, 0.30f);
					disAmbCol = new(0.58f, 0.42f, 0.42f);
					disSunE = 1.02f;
					disAmbE = 0.52f;
				}
				else if (pr.EmpDisrupt >= 0.65f)
				{
					// 太阳风暴 / 磁暴雷云 / 纳米云：深邃冷紫灰摄影棚
					disSkyTop = new(0.20f, 0.20f, 0.34f);
					disSkyHor = new(0.34f, 0.28f, 0.46f);
					disFogCol = new(0.28f, 0.25f, 0.40f);
					disFogDen = 0.00118f;
					disSunCol = new(0.76f, 0.80f, 1.0f);
					disAmbCol = new(0.50f, 0.48f, 0.66f);
					disSunE = 0.66f;
					disAmbE = 0.54f;
				}
				else if (pr.ToxicBio >= 0.55f || pr.BioMutation >= 0.55f)
				{
					// 强酸雨 / 氯气毒云 / 深红孢子：烟灰枯黄绿摄影棚
					Color tint = new(pr.ColorR, pr.ColorG, pr.ColorB);
					disSkyTop = new Color(0.24f, 0.26f, 0.22f).Lerp(tint * 0.45f, 0.45f);
					disSkyHor = new Color(0.42f, 0.44f, 0.32f).Lerp(tint * 0.62f, 0.48f);
					disFogCol = new Color(0.38f, 0.40f, 0.30f).Lerp(tint * 0.56f, 0.46f);
					disFogDen = 0.00145f;
					disSunCol = new Color(0.90f, 0.90f, 0.68f).Lerp(tint, 0.26f);
					disAmbCol = new(0.52f, 0.54f, 0.46f);
					disSunE = 0.72f;
					disAmbE = 0.58f;
				}
				else
				{
					// 强烈地震 / 海啸 / 龙卷风 / 泥石流：阴沉暗灰风暴摄影棚
					disSkyTop = new(0.26f, 0.28f, 0.31f);
					disSkyHor = new(0.40f, 0.42f, 0.44f);
					disFogCol = new(0.38f, 0.40f, 0.42f);
					disFogDen = 0.00135f;
					disSunCol = new(0.84f, 0.84f, 0.82f);
					disAmbCol = new(0.54f, 0.56f, 0.60f);
					disSunE = 0.70f;
					disAmbE = 0.58f;
				}
			}
			else if (hasAlien)
			{
				disSkyTop = new(0.14f, 0.17f, 0.28f); disSkyHor = new(0.24f, 0.30f, 0.46f);
				disFogCol = new(0.20f, 0.26f, 0.38f); disFogDen = 0.00105f;
				disSunCol = new(0.70f, 0.84f, 1.0f); disAmbCol = new(0.48f, 0.54f, 0.68f); disSunE = 0.62f; disAmbE = 0.50f;
			}
			else if (hasFire || hasWar)
			{
				disSkyTop = new(0.34f, 0.16f, 0.14f); disSkyHor = new(0.56f, 0.28f, 0.20f);
				disFogCol = new(0.48f, 0.25f, 0.20f); disFogDen = 0.00120f;
				disSunCol = new(1.0f, 0.62f, 0.34f); disAmbCol = new(0.58f, 0.42f, 0.42f); disSunE = 0.94f; disAmbE = 0.54f;
			}
			else if (hasPlague || hasZombie)
			{
				disSkyTop = new(0.22f, 0.26f, 0.22f); disSkyHor = new(0.36f, 0.40f, 0.32f);
				disFogCol = new(0.34f, 0.38f, 0.30f); disFogDen = 0.00125f;
				disSunCol = new(0.86f, 0.88f, 0.72f); disAmbCol = new(0.50f, 0.54f, 0.48f); disSunE = 0.70f; disAmbE = 0.58f;
			}

			tgtSkyTop = tgtSkyTop.Lerp(disSkyTop, severity);
			tgtSkyHor = tgtSkyHor.Lerp(disSkyHor, severity);
			tgtFogCol = tgtFogCol.Lerp(disFogCol, severity);
			tgtFogDen = Mathf.Lerp(tgtFogDen, disFogDen, severity);
			tgtSunCol = tgtSunCol.Lerp(disSunCol, severity);
			tgtAmbCol = tgtAmbCol.Lerp(disAmbCol, severity);
			tgtSunE = Mathf.Lerp(tgtSunE, disSunE, severity);
			tgtAmbE = Mathf.Lerp(tgtAmbE, disAmbE, severity);
		}

		float k = Math.Clamp(dt * 1.4f, 0.01f, 1f);
		_curSkyTop = _curSkyTop.Lerp(tgtSkyTop, k);
		_curSkyHorizon = _curSkyHorizon.Lerp(tgtSkyHor, k);
		_curFogColor = _curFogColor.Lerp(tgtFogCol, k);
		_curFogDensity = Mathf.Lerp(_curFogDensity, tgtFogDen, k);
		_curSunColor = _curSunColor.Lerp(tgtSunCol, k);
		_curAmbientColor = _curAmbientColor.Lerp(tgtAmbCol, k);
		_curSunEnergy = Mathf.Lerp(_curSunEnergy, tgtSunE, k);
		_curAmbientEnergy = Mathf.Lerp(_curAmbientEnergy, tgtAmbE, k);

		// 闪电劈落瞬间给全城加短暂白蓝强闪感；V2-A 统一使用纯色无缝摄影棚背景（彻底消除天空盒地平线）
		float flash = _lightningFlashBoost;
		Color studioCol = _curFogColor.Lerp(new Color(0.85f, 0.92f, 1.0f), flash * 0.40f);
		if (_worldEnv?.Environment is Godot.Environment env)
		{
			env.BackgroundMode = Godot.Environment.BGMode.Color;
			env.BackgroundColor = studioCol;
			env.FogEnabled = true;
			env.FogLightColor = studioCol;
			env.FogDensity = _curFogDensity;
			env.AmbientLightColor = _curAmbientColor;
			env.AmbientLightEnergy = _curAmbientEnergy + flash * 0.65f;
		}
		_onStudioStateUpdated?.Invoke(studioCol, severity);

		if (_sunLight != null)
		{
			_sunLight.LightColor = _curSunColor.Lerp(new Color(0.85f, 0.94f, 1.0f), flash * 0.5f);
			_sunLight.LightEnergy = _curSunEnergy + flash * 1.1f;

			// 实时同步太阳方向与光色给受光立体浓烟 Shader（迎光面暖亮 / 背光面炭黑）
			if (_smokeShaderMat != null)
			{
				Vector3 toSun = _sunLight.GlobalTransform.Basis.Z.Normalized();
				_smokeShaderMat.SetShaderParameter("u_sun_dir", toSun);
				_smokeShaderMat.SetShaderParameter("u_sun_color", _sunLight.LightColor);
			}
		}
	}

	private void SyncFireSmokeAndVolumetricClouds(SimulationEngine engine, WorldGridState grid, CityLayout layout, float deltaSec)
	{
		var flameMm = _flameMmi.Multimesh;
		var smokeMm = _smokeMmi.Multimesh;
		var cloudMm = _hazardCloudMmi.Multimesh;

		int flameIdx = 0;
		int smokeIdx = 0;
		int cloudIdx = 0;

		float cell = grid.CellSize;
		_emberSpawnAccum += deltaSec;
		bool spawnFireEmbers = _emberSpawnAccum >= 0.09f;
		if (spawnFireEmbers) _emberSpawnAccum = 0f;

		Color anomalyTint = new(grid.AnomalyColorR, grid.AnomalyColorG, grid.AnomalyColorB);

		// A. 渲染动态爆炸蘑菇黑烟 & 地震尘柱 / 毒气爆发云团
		for (int i = _smokePuffs.Count - 1; i >= 0; i--)
		{
			var puff = _smokePuffs[i];
			puff.Age += deltaSec;
			if (puff.Age >= puff.Duration)
			{
				_smokePuffs.RemoveAt(i);
				continue;
			}
			puff.Pos += puff.Vel * deltaSec;
			puff.Vel.Y *= (1f - MathF.Min(0.8f, deltaSec * 0.45f));
			_smokePuffs[i] = puff;

			float u = puff.Age / puff.Duration;
			float rad = Mathf.Lerp(puff.StartRadius, puff.EndRadius, MathF.Sqrt(u));
			float alpha = u < 0.15f ? (u / 0.15f) : (1f - (u - 0.15f) / 0.85f);

			if (puff.UseVolumetricTint)
			{
				if (cloudIdx < cloudMm.InstanceCount)
				{
					Color col = puff.Tint == Colors.White ? anomalyTint : puff.Tint;
					var basis = Basis.FromEuler(new Vector3(0f, puff.Seed + puff.Age * 0.45f, 0f)).Scaled(new Vector3(rad, rad * 0.72f, rad));
					cloudMm.SetInstanceTransform(cloudIdx, new Transform3D(basis, puff.Pos));
					cloudMm.SetInstanceColor(cloudIdx, col);
					cloudMm.SetInstanceCustomData(cloudIdx++, new Color(puff.Seed, 1.35f, 0.12f, alpha * 0.82f));
				}
			}
			else if (smokeIdx < smokeMm.InstanceCount)
			{
				float fireBounce = puff.FireBounce * (1f - u);
				var basis = Basis.FromEuler(new Vector3(0f, puff.Seed + puff.Age * 0.4f, 0f)).Scaled(new Vector3(rad, rad * 0.88f, rad));
				smokeMm.SetInstanceTransform(smokeIdx, new Transform3D(basis, puff.Pos));
				smokeMm.SetInstanceCustomData(smokeIdx++, new Color(puff.Seed, fireBounce, 0.92f, alpha));
			}
		}

		// B. 渲染 3D 巨型弯曲旋转龙卷风漏斗柱（当活跃灾难为游走风暴眼 + 强动能/风灾时精确跟踪移动风暴眼！）
		for (int dIdx = 0; dIdx < engine.Disasters.Count; dIdx++)
		{
			if (engine.Disasters[dIdx] is not ProceduralDisasterModule pm || !pm.IsActive) continue;
			var pr = pm.Profile;
			bool isFunnelStorm = pr.CoveragePattern == DisasterCoveragePattern.MovingEye
				&& (pr.KineticShock >= 0.45f || pr.Name.Contains("风") || pr.Name.Contains("涡") || pr.Name.Contains("旋"));
			if (!isFunnelStorm) continue;

			var cores = pm.GetActiveVisualCores();
			for (int c = 0; c < cores.Count; c++)
			{
				var (ex, ez, _) = cores[c];
				float gy = layout.SampleTerrainHeight(ex, ez);
				Color funnelCol = new Color(0.32f, 0.36f, 0.40f).Lerp(new Color(pr.ColorR, pr.ColorG, pr.ColorB), 0.35f);

				const int layers = 26;
				for (int lv = 0; lv < layers && cloudIdx < cloudMm.InstanceCount; lv++)
				{
					float t = lv / (float)(layers - 1);
					float h = 2.5f + t * 165f;
					// 真实漏斗曲线：贴地宽阔尘暴裙摆 -> 下半身纤细紧绷 -> 越往上呈喇叭状并入压顶黑云底
					float funnelR = lv < 3
						? (18f - lv * 3.5f)
						: (7.5f + MathF.Pow(t, 1.85f) * 48f);
					// 蛇形弯曲扭动轨迹
					float sway = t * 14f;
					float sx = ex + MathF.Sin(_clock * 1.9f + t * 5.2f + c * 2.1f) * sway;
					float sz = ez + MathF.Cos(_clock * 1.5f + t * 4.6f + c * 2.1f) * sway;
					float spin = _clock * (4.8f - t * 2.4f) + lv * 0.7f;

					var basis = Basis.FromEuler(new Vector3(0f, spin, 0f)).Scaled(new Vector3(funnelR * 1.85f, 11f + t * 14f, funnelR * 1.85f));
					cloudMm.SetInstanceTransform(cloudIdx, new Transform3D(basis, new Vector3(sx, gy + h, sz)));
					cloudMm.SetInstanceColor(cloudIdx, lv < 3 ? new Color(0.48f, 0.42f, 0.34f) : funnelCol * (0.72f + (1f - t) * 0.32f));
					cloudMm.SetInstanceCustomData(cloudIdx++, new Color(lv * 3.7f + c * 17f, 2.6f, 0.08f, 0.78f - t * 0.16f));
				}

				// 龙卷风漏斗周边持续卷起飞舞的残骸碎片
				if (spawnFireEmbers && _debris.Count < 290)
				{
					float ang = (float)(_vfxRng.NextDouble() * Math.PI * 2);
					float r0 = 8f + (float)_vfxRng.NextDouble() * 14f;
					_debris.Add(new ActiveDebris
					{
						Pos = new Vector3(ex + MathF.Cos(ang) * r0, gy + 4f + (float)_vfxRng.NextDouble() * 18f, ez + MathF.Sin(ang) * r0),
						Vel = new Vector3(-MathF.Sin(ang) * 24f, 14f + (float)_vfxRng.NextDouble() * 12f, MathF.Cos(ang) * 24f),
						Rot = Vector3.Zero,
						AngVel = new Vector3(11f, 14f, 9f),
						Scale = new Vector3(1.1f, 0.55f, 0.9f),
						Color = new Color(0.28f, 0.26f, 0.24f),
						Age = 0f,
						Duration = 1.9f
					});
				}
			}
		}

		// B.5 沙尘暴推进沙墙、暴风雪贴地白毛风带与海啸奔涌巨浪水墙（零改 Shader，复用羽化体积云与星火彩屑池！）
		bool showWeatherHero = engine.RemainingCountdownHours <= 5.0f && engine.EndState != SimulationEndState.DisasterAvertedVictory;
		if (showWeatherHero)
		{
			bool anySand = false, anyBlizzard = false, anyTsunami = false;
			for (int dIdx = 0; dIdx < engine.Disasters.Count; dIdx++)
			{
				var d = engine.Disasters[dIdx];
				string dName = d.Name;
				if (IsSandstormDisasterName(dName)) anySand = true;
				if (IsBlizzardDisasterName(dName) || (d is ProceduralDisasterModule pmB && pmB.Profile.ThermalExtreme >= 0.45f && pmB.Profile.FireHeat < 0.35f))
					anyBlizzard = true;
				if (IsTsunamiDisasterName(dName)) anyTsunami = true;
			}

			float heroPower = engine.RemainingCountdownHours <= 0f
				? 1.0f
				: Math.Clamp((5.0f - engine.RemainingCountdownHours) / 5.0f * 0.55f, 0.12f, 0.55f);

			float mapHalf = layout.HalfSize;

			// 1) 沙尘暴：沿真实风向横扫推进两排高 45~90m 的土黄/赤褐厚重沙墙云团
			if (anySand)
			{
				float wdX = MathF.Abs(grid.WindDirX) + MathF.Abs(grid.WindDirZ) > 0.1f ? grid.WindDirX : -0.92f;
				float wdZ = MathF.Abs(grid.WindDirX) + MathF.Abs(grid.WindDirZ) > 0.1f ? grid.WindDirZ : -0.38f;
				float perpX = -wdZ, perpZ = wdX;

				for (int wave = 0; wave < 2; wave++)
				{
					float travel = ((_clock * (22f + wave * 6f) + wave * mapHalf * 0.85f) % (mapHalf * 2.15f)) - mapHalf * 1.05f;
					for (int k = -9; k <= 9 && cloudIdx < cloudMm.InstanceCount; k++)
					{
						float spread = k * (mapHalf * 0.115f);
						float wx = wdX * travel + perpX * spread;
						float wz = layout.UrbanCenterZ + wdZ * travel + perpZ * spread;
						float gy = layout.SampleTerrainHeight(wx, wz);
						float hSeed = MathF.Abs(MathF.Sin(k * 12.7f + wave * 3.1f));
						float wRad = 52f + hSeed * 36f;
						float hRad = (42f + hSeed * 46f) * (0.65f + 0.35f * heroPower);
						var col = new Color(0.76f, 0.56f, 0.29f).Lerp(new Color(0.58f, 0.38f, 0.19f), hSeed);

						var basis = Basis.FromEuler(new Vector3(0f, _clock * 0.18f + k * 0.6f, 0f)).Scaled(new Vector3(wRad, hRad, wRad * 0.72f));
						cloudMm.SetInstanceTransform(cloudIdx, new Transform3D(basis, new Vector3(wx, gy + hRad * 0.44f, wz)));
						cloudMm.SetInstanceColor(cloudIdx, col);
						cloudMm.SetInstanceCustomData(cloudIdx++, new Color(k * 5.1f + wave * 19f, 0.9f, 0.05f, (0.34f + 0.26f * heroPower)));
					}
				}

				if (spawnFireEmbers && _debris.Count < 280)
				{
					for (int s = 0; s < 3; s++)
					{
						float rx = (float)(_vfxRng.NextDouble() * mapHalf * 1.4 - mapHalf * 0.7);
						float rz = (float)(_vfxRng.NextDouble() * mapHalf * 1.4 - mapHalf * 0.7) + layout.UrbanCenterZ * 0.5f;
						float rgy = layout.SampleTerrainHeight(rx, rz);
						_debris.Add(new ActiveDebris
						{
							Pos = new Vector3(rx, rgy + 2f + (float)_vfxRng.NextDouble() * 16f, rz),
							Vel = new Vector3(wdX * 32f, 2f + (float)_vfxRng.NextDouble() * 6f, wdZ * 32f),
							Rot = Vector3.Zero,
							AngVel = new Vector3(6f, 8f, 5f),
							Scale = new Vector3(1.1f, 0.35f, 0.8f),
							Color = new Color(0.76f, 0.58f, 0.32f),
							Age = 0f,
							Duration = 1.6f
						});
					}
				}
			}

			// 2) 暴风雪：贴地疾掠全城的冰白吹雪白毛风雾带（与斜飞雪片及海湾冻冰联动）
			if (anyBlizzard)
			{
				const int driftCount = 30;
				for (int b = 0; b < driftCount && cloudIdx < cloudMm.InstanceCount; b++)
				{
					float phase = (b * 0.61803f) % 1.0f;
					float speed = 34f + (b % 4) * 9f;
					float x = mapHalf - ((_clock * speed + phase * mapHalf * 2.2f) % (mapHalf * 2.2f));
					float z = -mapHalf * 0.85f + ((b / (float)driftCount) * mapHalf * 1.85f) + MathF.Sin(_clock * 0.9f + b) * 18f;
					float gy = layout.SampleTerrainHeight(x, z);
					float sx = 54f + (b % 3) * 20f;
					float sy = 10f + (b % 2) * 8f;
					var basis = Basis.FromEuler(new Vector3(0f, -0.35f + _clock * 0.14f, 0f)).Scaled(new Vector3(sx, sy, sx * 0.55f));
					cloudMm.SetInstanceTransform(cloudIdx, new Transform3D(basis, new Vector3(x, gy + sy * 0.42f, z)));
					cloudMm.SetInstanceColor(cloudIdx, new Color(0.86f, 0.93f, 1.0f));
					cloudMm.SetInstanceCustomData(cloudIdx++, new Color(b * 4.3f, 0.95f, 0.12f, 0.24f + 0.24f * heroPower));
				}
			}

			// 3) 海啸 / 沿海倒灌：沿东南正弦海岸线奔涌推进的两排巨型弧形涌浪水墙 + 高光白沫浪冠 + 拍岸水花
			if (anyTsunami)
			{
				// 海岸线法线由东南深海 (-0.707, -0.707) 扑向城市西北岸
				const float invSqrt2 = 0.70710678f;
				float coastSum = layout.CoastlineBaseSum;
				float maxAdvance = engine.RemainingCountdownHours <= 0f ? 112f : 42f;
				for (int wave = 0; wave < 2; wave++)
				{
					float cycle = (_clock * 0.26f + wave * 0.5f) % 1.0f;
					float distFromSea = -92f + cycle * (92f + maxAdvance); // 从深海 -92m 一路扑上沙滩/低洼街区
					float waveAlpha = MathF.Sin(cycle * MathF.PI) * (0.45f + 0.52f * heroPower);
					float crestH = (16f + 22f * MathF.Sin(cycle * MathF.PI)) * (0.55f + 0.45f * heroPower);
					float baseSum = coastSum - distFromSea;

					for (int s = -8; s <= 8 && cloudIdx + 1 < cloudMm.InstanceCount; s++)
					{
						float tangent = s * 22f;
						float cx = baseSum * 0.5f + tangent * invSqrt2;
						float cz = baseSum * 0.5f - tangent * invSqrt2;
						if (MathF.Abs(cx) > mapHalf * 1.02f || MathF.Abs(cz) > mapHalf * 1.02f) continue;

						float gy = MathF.Max(-4f, layout.SampleTerrainHeight(cx, cz));
						float sway = MathF.Sin(_clock * 1.8f + s * 0.9f + wave) * 2.2f;

						// 下层深青蓝涌浪水墙
						var bodyBasis = Basis.FromEuler(new Vector3(0f, MathF.PI * 0.25f, 0f)).Scaled(new Vector3(28f, crestH, 16f));
						cloudMm.SetInstanceTransform(cloudIdx, new Transform3D(bodyBasis, new Vector3(cx, gy + crestH * 0.36f, cz)));
						cloudMm.SetInstanceColor(cloudIdx, new Color(0.08f, 0.36f, 0.52f));
						cloudMm.SetInstanceCustomData(cloudIdx++, new Color(s * 3.1f + wave * 11f, 1.0f, 0.08f, Math.Clamp(waveAlpha * 0.92f, 0.16f, 0.78f)));

						// 顶缘纯白翻滚浪花泡沫冠
						var foamBasis = Basis.FromEuler(new Vector3(0f, MathF.PI * 0.25f + _clock * 0.3f, 0f)).Scaled(new Vector3(26f, crestH * 0.42f, 13f));
						cloudMm.SetInstanceTransform(cloudIdx, new Transform3D(foamBasis, new Vector3(cx - invSqrt2 * 4f, gy + crestH * 0.74f + sway * 0.3f, cz - invSqrt2 * 4f)));
						cloudMm.SetInstanceColor(cloudIdx, new Color(0.88f, 0.96f, 1.0f));
						cloudMm.SetInstanceCustomData(cloudIdx++, new Color(s * 7.3f + wave * 23f, 1.2f, 0.22f, Math.Clamp(waveAlpha, 0.20f, 0.85f)));
					}

					// 浪峰逼近岸线时迸射晶亮海沫水珠与白沫碎片
					if (cycle > 0.38f && spawnFireEmbers && _sparks.Count < 740)
					{
						for (int sp = 0; sp < 5; sp++)
						{
							float tangent = (float)(_vfxRng.NextDouble() * 240 - 120);
							float px = baseSum * 0.5f + tangent * invSqrt2;
							float pz = baseSum * 0.5f - tangent * invSqrt2;
							if (MathF.Abs(px) > mapHalf || MathF.Abs(pz) > mapHalf) continue;
							float pgy = MathF.Max(0f, layout.SampleTerrainHeight(px, pz));
							_sparks.Add(new ActiveSpark
							{
								Pos = new Vector3(px, pgy + crestH * 0.55f, pz),
								Vel = new Vector3(-invSqrt2 * (8f + (float)_vfxRng.NextDouble() * 14f), 8f + (float)_vfxRng.NextDouble() * 12f, -invSqrt2 * (8f + (float)_vfxRng.NextDouble() * 14f)),
								Age = 0f,
								Duration = 1.1f + (float)_vfxRng.NextDouble() * 0.7f,
								Scale = 0.85f + (float)_vfxRng.NextDouble() * 0.55f,
								IsPlasma = true
							});
						}
					}
				}
			}
		}

		// C. 渲染火场烈焰、翻滚浓烟与贴地柔软体积灾害云海（无硬边、无棋盘感！）
		float driftSpeed = 0.22f;
		for (int idx = 0; idx < grid.FireIntensity.Length; idx++)
		{
			float f = grid.FireIntensity[idx];
			float s = grid.SmokeDensity[idx];
			float p = grid.PathogenDensity[idx];
			float a = grid.AnomalyHazard[idx];
			if (f <= 0.08f && s <= 0.14f && p <= 0.14f && a <= 0.16f) continue;

			var (wx, wz) = grid.CellToWorldCenter(idx);
			float gy = layout.SampleTerrainHeight(wx, wz);

			if (f > 0.14f)
			{
				// 打破棋盘格插秧阵列：所有火簇均施加较大连续随机偏移与自然高宽起伏，并顺着真实风向微倾，形成连绵有机的真实火线！
				int tongues = f > 0.55f ? 3 : (f > 0.28f ? 2 : 1);
				float windTilt = Math.Clamp(grid.WindSpeedMps * 0.014f, 0.04f, 0.26f);
				for (int t = 0; t < tongues && flameIdx < flameMm.InstanceCount; t++)
				{
					float hSeed = ((idx * 73 + t * 29 + 11) % 997) / 997f;
					float hSeed2 = ((idx * 47 + t * 61 + 7) % 883) / 883f;
					float jx = (hSeed - 0.5f) * cell * 0.92f;
					float jz = (hSeed2 - 0.5f) * cell * 0.92f;
					float fx = wx + jx;
					float fz = wz + jz;
					float fgy = layout.SampleTerrainHeight(fx, fz);

					float ang = hSeed * MathF.PI * 2f;
					float sizeVar = 0.72f + 0.56f * hSeed2;
					float width = cell * (t == 0 ? 0.66f : 0.44f) * (0.45f + 0.75f * f) * sizeVar;
					float height = cell * (t == 0 ? 0.95f : 0.62f) * (0.35f + 1.05f * f) * (0.75f + 0.50f * hSeed);

					var basis = Basis.FromEuler(new Vector3(grid.WindDirZ * windTilt, ang, -grid.WindDirX * windTilt))
						.ScaledLocal(new Vector3(width, height, width));
					flameMm.SetInstanceTransform(flameIdx, new Transform3D(basis, new Vector3(fx, fgy + height * 0.42f, fz)));
					flameMm.SetInstanceCustomData(flameIdx++, new Color(hSeed * 30f, 0.55f + f * 0.95f, 1.0f, Math.Clamp(0.45f + f * 0.65f, 0.45f, 0.96f)));
				}

				if (spawnFireEmbers && f > 0.35f && _sparks.Count < 740 && _vfxRng.NextDouble() < 0.25)
				{
					float wSpd = Math.Clamp(grid.WindSpeedMps * 0.65f, 2.5f, 12.0f);
					_sparks.Add(new ActiveSpark
					{
						Pos = new Vector3(wx + (float)(_vfxRng.NextDouble() - 0.5) * cell * 0.8f, gy + 2.5f, wz + (float)(_vfxRng.NextDouble() - 0.5) * cell * 0.8f),
						Vel = new Vector3(grid.WindDirX * wSpd + (float)(_vfxRng.NextDouble() - 0.5) * 3.5f, 5.5f + (float)_vfxRng.NextDouble() * 5.5f, grid.WindDirZ * wSpd + (float)(_vfxRng.NextDouble() - 0.5) * 3.5f),
						Age = 0f,
						Duration = 1.4f + (float)_vfxRng.NextDouble() * 1.1f,
						Scale = 0.55f + (float)_vfxRng.NextDouble() * 0.45f,
						IsPlasma = false
					});
				}
			}

			if (s > 0.14f && smokeIdx < smokeMm.InstanceCount)
			{
				float hSeed = ((idx * 41) % 313) / 313f;
				float driftCycle = (_clock * 0.24f + hSeed) % 1.0f;
				float riseY = 8f + driftCycle * 26f;
				float windDrift = driftCycle * (8f + grid.WindSpeedMps * 1.1f);
				float rad = cell * (0.58f + s * 0.52f) * (0.85f + driftCycle * 0.55f);
				float alpha = MathF.Sin(driftCycle * MathF.PI) * Math.Clamp(s * 0.95f, 0.18f, 0.88f);

				var basis = Basis.FromEuler(new Vector3(0f, hSeed * 6.28f + _clock * 0.2f, 0f)).Scaled(new Vector3(rad, rad * 0.78f, rad));
				smokeMm.SetInstanceTransform(smokeIdx, new Transform3D(basis, new Vector3(wx + grid.WindDirX * windDrift, gy + riseY, wz + grid.WindDirZ * windDrift)));
				smokeMm.SetInstanceCustomData(smokeIdx++, new Color(hSeed * 25f, Math.Clamp(f * 1.1f, 0f, 1f), 0.55f, alpha));
			}

			// 体积感翻滚灾害云雾（暴雪贴地白雾 / 氯气酸雨毒云 / 地震尘霾 / 瘟疫薄雾）：错落偏移打破格子感，宽大低矮自然贴地
			float cloudVal = MathF.Max(a, p);
			if (cloudVal > 0.16f && cloudIdx < cloudMm.InstanceCount)
			{
				// 适度交错稀疏采点，用更大更蓬松互相融合的体积云团覆盖整个区域，画面比密集小方格真实 10 倍！
				int gx = idx % grid.Resolution;
				int gz = idx / grid.Resolution;
				bool renderCloud = cloudVal > 0.55f || ((gx + gz) % 2 == 0);
				if (renderCloud)
				{
					float hSeed = ((idx * 89 + 17) % 509) / 509f;
					float jx = (hSeed - 0.5f) * cell * 0.72f + MathF.Sin(_clock * driftSpeed + hSeed * 12f) * cell * 0.28f;
					float jz = (((idx * 53) % 401) / 401f - 0.5f) * cell * 0.72f + MathF.Cos(_clock * driftSpeed * 0.8f + hSeed * 9f) * cell * 0.24f;

					float cx = wx + jx;
					float cz = wz + jz;
					float cgy = layout.SampleTerrainHeight(cx, cz);

					float horizScale = cell * (1.35f + cloudVal * 0.95f);
					float vertScale = cell * (0.34f + cloudVal * 0.36f);
					float yaw = hSeed * 6.28f + _clock * 0.12f;

					Color col = a >= p
						? anomalyTint
						: new Color(0.46f, 0.78f, 0.26f);
					float glow = (anomalyTint.B > 0.8f && anomalyTint.R > 0.6f) ? 0.35f : 0.10f;
					float alpha = Math.Clamp((cloudVal - 0.12f) * 0.78f, 0.14f, 0.64f);

					var basis = Basis.FromEuler(new Vector3(0f, yaw, 0f)).Scaled(new Vector3(horizScale, vertScale, horizScale));
					cloudMm.SetInstanceTransform(cloudIdx, new Transform3D(basis, new Vector3(cx, cgy + vertScale * 0.35f, cz)));
					cloudMm.SetInstanceColor(cloudIdx, col);
					cloudMm.SetInstanceCustomData(cloudIdx++, new Color(hSeed * 40f, 0.95f + cloudVal * 0.6f, glow, alpha));
				}
			}
		}

		flameMm.VisibleInstanceCount = flameIdx;
		smokeMm.VisibleInstanceCount = smokeIdx;
		cloudMm.VisibleInstanceCount = cloudIdx;
	}

	private void UpdateMeteorsExplosionsAndBeams(float deltaSec)
	{
		var fbMm = _fireballMmi.Multimesh;
		var ringMm = _shockwaveMmi.Multimesh;
		var beamMm = _beamMmi.Multimesh;
		int fbIdx = 0, ringIdx = 0, beamIdx = 0;

		// A. 推进高空斜坠陨石弹道，沿途喷洒尾焰火星与黑烟，触地瞬间正式引爆！
		for (int i = _meteors.Count - 1; i >= 0; i--)
		{
			var m = _meteors[i];
			m.Age += deltaSec;
			m.TrailTimer += deltaSec;
			float t = Math.Clamp(m.Age / m.FlightDuration, 0f, 1f);
			// 加速下坠感
			float eased = t * t * (0.4f + 0.6f * t);
			Vector3 curPos = m.StartPos.Lerp(m.TargetPos, eased);
			Vector3 dir = (m.TargetPos - m.StartPos).Normalized();

			if (fbIdx < fbMm.InstanceCount)
			{
				// 炽热流星火核 + 拉伸尾焰
				Vector3 up = MathF.Abs(dir.Y) > 0.95f ? Vector3.Right : Vector3.Up;
				Vector3 right = dir.Cross(up).Normalized();
				Vector3 orthoUp = right.Cross(dir).Normalized();
				var basis = new Basis(right, orthoUp, -dir).Scaled(new Vector3(7.5f, 7.5f, 34.0f));
				fbMm.SetInstanceTransform(fbIdx, new Transform3D(basis, curPos - dir * 8f));
				fbMm.SetInstanceCustomData(fbIdx++, new Color(i * 11.3f, 1.95f, 0.0f, 0.98f));
			}

			if (m.TrailTimer >= 0.045f)
			{
				m.TrailTimer = 0f;
				if (_smokePuffs.Count < 245)
				{
					_smokePuffs.Add(new ActiveSmokePuff
					{
						Pos = curPos - dir * 12f,
						Vel = new Vector3((float)(_vfxRng.NextDouble() - 0.5) * 4f, 2.5f, (float)(_vfxRng.NextDouble() - 0.5) * 4f),
						StartRadius = 5.5f,
						EndRadius = 18.0f,
						Age = 0f,
						Duration = 1.9f,
						Seed = (float)_vfxRng.NextDouble() * 100f,
						FireBounce = 0.92f,
						UseVolumetricTint = false
					});
				}
				if (_sparks.Count < 750)
				{
					_sparks.Add(new ActiveSpark
					{
						Pos = curPos,
						Vel = -dir * 35f + new Vector3((float)(_vfxRng.NextDouble() - 0.5) * 18f, (float)(_vfxRng.NextDouble() - 0.5) * 18f, (float)(_vfxRng.NextDouble() - 0.5) * 18f),
						Age = 0f,
						Duration = 0.55f,
						Scale = 1.25f,
						IsPlasma = false
					});
				}
			}

			if (m.Age >= m.FlightDuration)
			{
				_meteors.RemoveAt(i);
				// 轰然触地引爆：主火球 + 飞溅岩浆 + 岩石瓦砾 + 强震屏！
				SpawnVisualEvent(DisasterVfxType.BombExplosion, m.TargetPos.X, m.TargetPos.Z, m.TargetPos.Y, m.Radius * 1.15f);
				SpawnDebrisBurst(m.TargetPos, m.Radius, count: 16, new Color(0.28f, 0.16f, 0.12f), new Color(0.18f, 0.16f, 0.16f));
				continue;
			}
			_meteors[i] = m;
		}

		// B. 渲染主火球、冲击波环与外星轨道光柱
		for (int i = _explosions.Count - 1; i >= 0; i--)
		{
			var ex = _explosions[i];
			ex.Age += deltaSec;
			if (ex.Age >= ex.Duration)
			{
				_explosions.RemoveAt(i);
				continue;
			}
			_explosions[i] = ex;

			float u = ex.Age / ex.Duration;

			if (ex.Kind == DisasterVfxType.BombExplosion)
			{
				if (u < 0.78f && fbIdx < fbMm.InstanceCount)
				{
					float fu = u / 0.78f;
					float easeOut = 1f - MathF.Pow(1f - fu, 3f);
					float diam = ex.Radius * (0.28f + easeOut * 1.45f);
					float heat = Mathf.Lerp(1.65f, 0.35f, fu);
					float alpha = fu < 0.12f ? 1f : (1f - (fu - 0.12f) / 0.88f);

					var basis = Basis.FromEuler(new Vector3(0f, ex.Seed + ex.Age * 0.9f, 0f)).Scaled(new Vector3(diam, diam * 0.92f, diam));
					fbMm.SetInstanceTransform(fbIdx, new Transform3D(basis, ex.Pos + Vector3.Up * (diam * 0.34f)));
					fbMm.SetInstanceCustomData(fbIdx++, new Color(ex.Seed, heat, 0.0f, alpha));
				}

				if (u < 0.55f && ringIdx < ringMm.InstanceCount)
				{
					float ru = u / 0.55f;
					float ringRadius = ex.Radius * (0.18f + MathF.Sqrt(ru) * 2.15f);
					float alpha = MathF.Pow(1f - ru, 1.5f);

					var basis = Basis.Identity.Scaled(new Vector3(ringRadius, 1.6f * (1f - ru * 0.6f), ringRadius));
					ringMm.SetInstanceTransform(ringIdx, new Transform3D(basis, ex.Pos + Vector3.Up * 1.1f));
					ringMm.SetInstanceCustomData(ringIdx++, new Color(0.0f, 4.0f, 2.4f, alpha));
				}
			}
			else
			{
				if (ex.Age < 0.32f && ringIdx < ringMm.InstanceCount)
				{
					float lu = ex.Age / 0.32f;
					float lockR = ex.Radius * (1.8f - lu * 1.35f);
					var basis = Basis.Identity.Scaled(new Vector3(lockR, 1.8f, lockR));
					ringMm.SetInstanceTransform(ringIdx, new Transform3D(basis, ex.Pos + Vector3.Up * 1.2f));
					ringMm.SetInstanceCustomData(ringIdx++, new Color(1.0f, 8.0f, 2.8f, 0.9f));
				}
				else
				{
					float bu = Math.Clamp((ex.Age - 0.32f) / (ex.Duration - 0.32f), 0f, 1f);
					if (bu < 0.75f && beamIdx + 1 < beamMm.InstanceCount)
					{
						float beamLife = bu / 0.75f;
						float widthFactor = beamLife < 0.15f ? (beamLife / 0.15f) : (1f - (beamLife - 0.15f) / 0.85f);
						float beamH = 420f;

						float outerR = ex.Radius * 0.52f * widthFactor;
						var outerBasis = Basis.Identity.Scaled(new Vector3(outerR, beamH, outerR));
						beamMm.SetInstanceTransform(beamIdx, new Transform3D(outerBasis, ex.Pos + Vector3.Up * (beamH * 0.5f)));
						beamMm.SetInstanceCustomData(beamIdx++, new Color(1.0f, 10.0f, 2.5f, 0.75f * widthFactor));

						float innerR = outerR * 0.42f;
						var innerBasis = Basis.Identity.Scaled(new Vector3(innerR, beamH, innerR));
						beamMm.SetInstanceTransform(beamIdx, new Transform3D(innerBasis, ex.Pos + Vector3.Up * (beamH * 0.5f)));
						beamMm.SetInstanceCustomData(beamIdx++, new Color(0.0f, 14.0f, 3.8f, 0.95f * widthFactor));
					}

					if (bu < 0.65f && ringIdx < ringMm.InstanceCount)
					{
						float ru = bu / 0.65f;
						float ringR = ex.Radius * (0.25f + MathF.Sqrt(ru) * 2.4f);
						var basis = Basis.Identity.Scaled(new Vector3(ringR, 2.0f, ringR));
						ringMm.SetInstanceTransform(ringIdx, new Transform3D(basis, ex.Pos + Vector3.Up * 1.2f));
						ringMm.SetInstanceCustomData(ringIdx++, new Color(1.0f, 7.0f, 3.0f, MathF.Pow(1f - ru, 1.4f)));
					}
				}
			}
		}

		fbMm.VisibleInstanceCount = fbIdx;
		ringMm.VisibleInstanceCount = ringIdx;
		beamMm.VisibleInstanceCount = beamIdx;
	}

	private void UpdateLightnings(float deltaSec)
	{
		var mm = _lightningMmi.Multimesh;
		int idx = 0;

		for (int i = _lightnings.Count - 1; i >= 0; i--)
		{
			var lt = _lightnings[i];
			lt.Age += deltaSec;
			if (lt.Age >= lt.Duration)
			{
				_lightnings.RemoveAt(i);
				continue;
			}
			_lightnings[i] = lt;

			// 真实雷电双次闪回包络（亮 -> 微暗 -> 二次回击闪亮 -> 淡出）
			float u = lt.Age / lt.Duration;
			float flicker = u < 0.28f ? 1.0f : (u < 0.48f ? 0.25f : (u < 0.72f ? 0.95f : (1f - (u - 0.72f) / 0.28f)));

			for (int s = 0; s < lt.SegmentStarts.Length && idx < mm.InstanceCount; s++)
			{
				Vector3 pA = lt.SegmentStarts[s];
				Vector3 pB = lt.SegmentEnds[s];
				Vector3 delta = pB - pA;
				float len = delta.Length();
				if (len < 0.1f) continue;

				Vector3 dir = delta / len;
				Vector3 up = MathF.Abs(dir.Y) > 0.95f ? Vector3.Right : Vector3.Up;
				Vector3 right = dir.Cross(up).Normalized();
				Vector3 orthoUp = right.Cross(dir).Normalized();

				float th = lt.Thicknesses[s] * (0.7f + 0.5f * flicker);
				var basis = new Basis(right, orthoUp, -dir).Scaled(new Vector3(th, th, len * 1.04f));
				mm.SetInstanceTransform(idx, new Transform3D(basis, (pA + pB) * 0.5f));
				mm.SetInstanceCustomData(idx++, new Color(1.0f, 16.0f, 4.2f, flicker));
			}
		}

		mm.VisibleInstanceCount = idx;
	}

	private void UpdateSparks(float deltaSec)
	{
		var sparkMm = _sparkMmi.Multimesh;
		int idx = 0;

		for (int i = _sparks.Count - 1; i >= 0; i--)
		{
			var sp = _sparks[i];
			sp.Age += deltaSec;
			if (sp.Age >= sp.Duration)
			{
				_sparks.RemoveAt(i);
				continue;
			}

			float gravity = sp.Vel.LengthSquared() > 140f ? -26f : -2.5f;
			sp.Vel.Y += gravity * deltaSec;
			sp.Pos += sp.Vel * deltaSec;
			if (sp.Pos.Y < 0.2f)
			{
				sp.Pos.Y = 0.2f;
				sp.Vel.Y = MathF.Abs(sp.Vel.Y) * 0.35f;
				sp.Vel.X *= 0.6f;
				sp.Vel.Z *= 0.6f;
			}
			_sparks[i] = sp;

			if (idx < sparkMm.InstanceCount)
			{
				float u = sp.Age / sp.Duration;
				float speed = sp.Vel.Length();
				Vector3 dir = speed > 0.1f ? sp.Vel / speed : Vector3.Up;
				Vector3 up = MathF.Abs(dir.Y) > 0.95f ? Vector3.Right : Vector3.Up;
				Vector3 right = dir.Cross(up).Normalized();
				Vector3 orthoUp = right.Cross(dir).Normalized();

				float streakLen = Math.Clamp(speed * 0.12f, 0.55f, 3.6f) * sp.Scale;
				float thick = sp.Scale * (1f - u * 0.5f);
				var basis = new Basis(right, orthoUp, -dir).Scaled(new Vector3(thick, thick, streakLen));

				sparkMm.SetInstanceTransform(idx, new Transform3D(basis, sp.Pos));
				sparkMm.SetInstanceCustomData(idx++, new Color(sp.IsPlasma ? 1.0f : 0.0f, 6.0f, 3.2f, 1f - u));
			}
		}

		sparkMm.VisibleInstanceCount = idx;
	}

	private void UpdateDebris(SimulationEngine engine, float deltaSec)
	{
		var mm = _debrisMmi.Multimesh;
		var layout = engine.Layout;
		int idx = 0;

		for (int i = _debris.Count - 1; i >= 0; i--)
		{
			var d = _debris[i];
			d.Age += deltaSec;
			if (d.Age >= d.Duration)
			{
				_debris.RemoveAt(i);
				continue;
			}

			d.Vel.Y -= 24f * deltaSec;
			d.Pos += d.Vel * deltaSec;
			d.Rot += d.AngVel * deltaSec;

			float gy = layout.SampleTerrainHeight(d.Pos.X, d.Pos.Z) + 0.25f;
			if (d.Pos.Y < gy)
			{
				d.Pos.Y = gy;
				d.Vel.Y = MathF.Abs(d.Vel.Y) * 0.28f;
				d.Vel.X *= 0.55f;
				d.Vel.Z *= 0.55f;
				d.AngVel *= 0.5f;
			}
			_debris[i] = d;

			if (idx < mm.InstanceCount)
			{
				float fade = d.Age > d.Duration * 0.75f ? Math.Clamp((d.Duration - d.Age) / (d.Duration * 0.25f), 0.05f, 1f) : 1f;
				var basis = Basis.FromEuler(d.Rot).Scaled(d.Scale * fade);
				mm.SetInstanceTransform(idx, new Transform3D(basis, d.Pos));
				mm.SetInstanceColor(idx++, d.Color);
			}
		}

		mm.VisibleInstanceCount = idx;
	}

	/// <summary>
	/// 3D 空间动态天气降水（沙尘暴狂沙 / 暴风雪白毛风 / 海啸风暴暴雨 / 火山灰 / 孢子微粒），并按空间覆盖场自然显隐！
	/// </summary>
	private void UpdateWeatherPrecipitation(SimulationEngine engine, float deltaSec)
	{
		var mm = _precipMmi.Multimesh;
		if (engine.RemainingCountdownHours > 6.0f || engine.EndState == SimulationEndState.DisasterAvertedVictory)
		{
			mm.VisibleInstanceCount = 0;
			return;
		}

		WeatherPrecipMode mode = WeatherPrecipMode.None;
		Color precipCol = Colors.White;
		ProceduralDisasterModule? procMod = null;

		for (int i = 0; i < engine.Disasters.Count; i++)
		{
			var d = engine.Disasters[i];
			if (IsSandstormDisasterName(d.Name))
			{
				mode = WeatherPrecipMode.Sandstorm;
				precipCol = new Color(0.86f, 0.66f, 0.36f);
				if (d is ProceduralDisasterModule pmS) procMod = pmS;
				break;
			}
			if (IsBlizzardDisasterName(d.Name))
			{
				mode = WeatherPrecipMode.BlizzardSnow;
				precipCol = new Color(0.93f, 0.97f, 1.0f);
				if (d is ProceduralDisasterModule pmBl) procMod = pmBl;
				break;
			}
			if (IsTsunamiDisasterName(d.Name))
			{
				mode = WeatherPrecipMode.AcidOrHeavyRain;
				precipCol = new Color(0.76f, 0.88f, 0.96f);
				if (d is ProceduralDisasterModule pmTs) procMod = pmTs;
				break;
			}
			if (d is ProceduralDisasterModule pm)
			{
				procMod = pm;
				var pr = pm.Profile;
				if (pr.ThermalExtreme >= 0.45f && pr.FireHeat < 0.35f)
				{
					mode = WeatherPrecipMode.BlizzardSnow;
					precipCol = new Color(0.92f, 0.96f, 1.0f);
					break;
				}
				if (pr.Name.Contains("雨") || pr.Name.Contains("泥石流") || pr.Name.Contains("酸"))
				{
					mode = WeatherPrecipMode.AcidOrHeavyRain;
					precipCol = pr.ToxicBio >= 0.5f ? new Color(0.84f, 0.94f, 0.42f) : new Color(0.76f, 0.84f, 0.94f);
					break;
				}
				if (pr.FireHeat >= 0.50f)
				{
					mode = WeatherPrecipMode.VolcanicAsh;
					precipCol = new Color(0.95f, 0.62f, 0.34f);
					break;
				}
				if (pr.ToxicBio >= 0.45f || pr.BioMutation >= 0.45f || pr.EmpDisrupt >= 0.55f)
				{
					mode = WeatherPrecipMode.SporesOrNano;
					precipCol = new Color(pr.ColorR, pr.ColorG, pr.ColorB);
					break;
				}
			}
			else if (d is FireDisasterModule || d is WarBombingModule)
			{
				mode = WeatherPrecipMode.VolcanicAsh;
				precipCol = new Color(0.92f, 0.58f, 0.30f);
			}
			else if (d is PlagueDisasterModule)
			{
				mode = WeatherPrecipMode.SporesOrNano;
				precipCol = new Color(0.62f, 0.92f, 0.36f);
			}
		}

		if (mode == WeatherPrecipMode.None)
		{
			mm.VisibleInstanceCount = 0;
			return;
		}

		float ramp = engine.RemainingCountdownHours <= 0f
			? 1.0f
			: Math.Clamp((6.0f - engine.RemainingCountdownHours) / 6.0f * 0.52f, 0.08f, 0.52f);

		Vector3 anchor = _camera != null ? _camera.FocusTarget : Vector3.Zero;
		float span = _camera != null ? Math.Clamp(_camera.Distance * 0.72f, 85f, 220f) : 140f;
		float heightSpan = Math.Clamp(span * 0.62f, 65f, 130f);
		int activeBudget = (int)(_precipPool.Length * ramp);

		Vector3 fallVel = mode switch
		{
			WeatherPrecipMode.Sandstorm       => new Vector3(-46f, -6.5f, -18f),
			WeatherPrecipMode.BlizzardSnow    => new Vector3(-32f, -16f, -14f),
			WeatherPrecipMode.AcidOrHeavyRain => new Vector3(-14f, -72f, -6f),
			WeatherPrecipMode.VolcanicAsh     => new Vector3(-9f, -5.5f, -4f),
			_                                 => new Vector3(-4.5f, -2.0f, 3.2f)
		};

		Vector3 dir = fallVel.Normalized();
		Vector3 up = MathF.Abs(dir.Y) > 0.96f ? Vector3.Right : Vector3.Up;
		Vector3 right = dir.Cross(up).Normalized();
		Vector3 orthoUp = right.Cross(dir).Normalized();
		Basis rainAlign = new(right, -dir, orthoUp);

		var grid = engine.Grid;
		int idx = 0;

		for (int i = 0; i < activeBudget && idx < mm.InstanceCount; i++)
		{
			ref var p = ref _precipPool[i];
			Vector3 turb = mode is WeatherPrecipMode.Sandstorm or WeatherPrecipMode.BlizzardSnow or WeatherPrecipMode.VolcanicAsh or WeatherPrecipMode.SporesOrNano
				? new Vector3(MathF.Sin(_clock * (mode == WeatherPrecipMode.Sandstorm ? 3.6f : 2.1f) + p.Phase) * (mode == WeatherPrecipMode.Sandstorm ? 11.0f : 6.5f), 0f, MathF.Cos(_clock * 1.7f + p.Phase) * 6.5f)
				: Vector3.Zero;

			p.Offset += (fallVel * p.SpeedMul + turb) * deltaSec;

			if (p.Offset.Y < 0f) p.Offset.Y += heightSpan;
			if (p.Offset.Y > heightSpan) p.Offset.Y -= heightSpan;
			if (p.Offset.X < -span) p.Offset.X += span * 2f;
			if (p.Offset.X > span) p.Offset.X -= span * 2f;
			if (p.Offset.Z < -span) p.Offset.Z += span * 2f;
			if (p.Offset.Z > span) p.Offset.Z -= span * 2f;

			float wx = anchor.X + p.Offset.X;
			float wz = anchor.Z + p.Offset.Z;

			// 遵循真实空间覆盖范围：局域性灾害在无灾区自然稀疏消失，进入风暴眼/锋面内扑面而来！
			if (procMod != null && procMod.IsActive && procMod.Profile.CoveragePattern != DisasterCoveragePattern.CitywideBlanket)
			{
				float localCov = procMod.EvaluateSpatialIntensity(wx, wz, grid.MapSize);
				if (localCov < 0.08f && (i % 5 != 0)) continue;
			}

			float gy = engine.Layout.SampleTerrainHeight(wx, wz);
			Vector3 pos = new(wx, gy + p.Offset.Y + 0.5f, wz);

			Basis basis = mode switch
			{
				WeatherPrecipMode.AcidOrHeavyRain => rainAlign.Scaled(new Vector3(0.45f * p.SizeMul, 6.2f * p.SizeMul, 0.45f * p.SizeMul)),
				WeatherPrecipMode.Sandstorm       => rainAlign.Scaled(new Vector3(0.95f * p.SizeMul, 7.6f * p.SizeMul, 0.95f * p.SizeMul)),
				WeatherPrecipMode.BlizzardSnow    => rainAlign.Scaled(new Vector3(1.85f * p.SizeMul, 2.8f * p.SizeMul, 1.85f * p.SizeMul)),
				WeatherPrecipMode.VolcanicAsh     => Basis.FromEuler(new Vector3(_clock + p.Phase, _clock * 1.4f, p.Phase)).Scaled(new Vector3(1.4f * p.SizeMul, 0.45f * p.SizeMul, 1.4f * p.SizeMul)),
				_                                 => Basis.FromEuler(new Vector3(0f, _clock + p.Phase, 0f)).Scaled(new Vector3(1.25f * p.SizeMul, 1.25f * p.SizeMul, 1.25f * p.SizeMul))
			};

			mm.SetInstanceTransform(idx, new Transform3D(basis, pos));
			mm.SetInstanceColor(idx++, precipCol);
		}

		mm.VisibleInstanceCount = idx;
	}

	private void UpdateFlashLights(float deltaSec)
	{
		for (int i = 0; i < _flashLights.Length; i++)
		{
			if (_flashLights[i].Duration <= 0f) continue;
			_flashLights[i].Age += deltaSec;
			if (_flashLights[i].Age >= _flashLights[i].Duration)
			{
				_flashLights[i].Duration = 0f;
				_flashLights[i].Light.Visible = false;
			}
			else
			{
				float u = _flashLights[i].Age / _flashLights[i].Duration;
				_flashLights[i].Light.LightEnergy = _flashLights[i].PeakEnergy * MathF.Pow(1f - u, 2.0f);
			}
		}
	}
}
