using System;
using System.Collections.Generic;
using Core.Simulation;
using Core.Simulation.Disasters;
using Core.Simulation.World;
using Godot;

namespace Engine.Presentation.World;

/// <summary>
/// 电影级灾难 VFX 特效管理器（纯 GPU MultiMesh + 自定义 Shader + 动态点光源池）：
/// - 摇曳多簇体积感烈焰（stylized_fire.gdshader）+ 升腾翻滚带火光反射浓烟（rolling_smoke.gdshader）
/// - 战争轰炸 / 燃气殉爆：瞬间白闪点光源 + 翻滚膨胀火球 + 贴地冲击波光环 + 抛物线飞溅火星 + 蘑菇黑烟柱
/// - 外星人轨道光束：锁定收缩光环 + 420m 双层通天高能光柱 + 等离子冲击波与电浆火花
/// </summary>
public partial class DisasterVfxManager : Node3D
{
	private struct ActiveExplosion
	{
		public Vector3 Pos;
		public float Radius;
		public float Age;
		public float Duration;
		public float Seed;
		public bool IsOrbital;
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

	private struct FlashLightSlot
	{
		public OmniLight3D Light;
		public float Age;
		public float Duration;
		public float PeakEnergy;
	}

	private MultiMeshInstance3D _flameMmi = null!;
	private MultiMeshInstance3D _fireballMmi = null!;
	private MultiMeshInstance3D _smokeMmi = null!;
	private MultiMeshInstance3D _shockwaveMmi = null!;
	private MultiMeshInstance3D _beamMmi = null!;
	private MultiMeshInstance3D _sparkMmi = null!;
	private MultiMeshInstance3D _pathogenMmi = null!;

	private readonly List<ActiveExplosion> _explosions = new(32);
	private readonly List<ActiveSmokePuff> _smokePuffs = new(256);
	private readonly List<ActiveSpark> _sparks = new(700);
	private readonly FlashLightSlot[] _flashLights = new FlashLightSlot[6];
	private readonly Random _vfxRng = new();

	private float _clock;
	private float _emberSpawnAccum;

	public override void _Ready()
	{
		var fireShader = ResourceLoader.Load<Shader>("res://Shaders/stylized_fire.gdshader");
		var smokeShader = ResourceLoader.Load<Shader>("res://Shaders/rolling_smoke.gdshader");
		var energyShader = ResourceLoader.Load<Shader>("res://Shaders/energy_shockwave.gdshader");

		// 1. 高细分火焰簇网格（8 段竖向环让顶点着色器火舌平滑摇曳）
		var flameMesh = new CylinderMesh
		{
			TopRadius = 0.08f,
			BottomRadius = 0.65f,
			Height = 1.0f,
			RadialSegments = 10,
			Rings = 6,
			CapTop = false,
			CapBottom = false
		};
		_flameMmi = CreateCustomPool("DynamicFlames", flameMesh, 4096, fireShader);

		// 2. 爆炸火球网格
		var fireballMesh = new SphereMesh { Radius = 0.5f, RadialSegments = 14, Rings = 10 };
		_fireballMmi = CreateCustomPool("ExplosionFireballs", fireballMesh, 128, fireShader);

		// 3. 翻滚浓烟团网格
		var smokeMesh = new SphereMesh { Radius = 0.55f, RadialSegments = 12, Rings = 8 };
		_smokeMmi = CreateCustomPool("RollingSmoke", smokeMesh, 2048, smokeShader);

		// 4. 爆炸/轨道冲击波光环网格
		var ringMesh = new TorusMesh { InnerRadius = 0.78f, OuterRadius = 1.0f, Rings = 24, RingSegments = 8 };
		_shockwaveMmi = CreateCustomPool("ShockwaveRings", ringMesh, 128, energyShader);

		// 5. 外星通天轨道光柱网格
		var beamMesh = new CylinderMesh { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 1.0f, RadialSegments = 16, Rings = 4, CapTop = false, CapBottom = false };
		_beamMmi = CreateCustomPool("OrbitalBeams", beamMesh, 32, energyShader);

		// 6. 高速飞溅火星与火场余烬粒子池（加法高亮）
		var sparkMesh = new BoxMesh { Size = new Vector3(0.28f, 0.28f, 1.0f) };
		_sparkMmi = CreateCustomPool("EmberSparks", sparkMesh, 800, energyShader);

		// 7. 瘟疫病原体贴地薄雾
		var pathogenMesh = new CylinderMesh { TopRadius = 0.5f, BottomRadius = 0.54f, Height = 1.2f, RadialSegments = 10 };
		_pathogenMmi = CreateColorPool("PathogenFog", pathogenMesh, 1024, transparentAlpha: 0.30f);

		// 8. 复用动态爆炸闪光点光源池（照亮周围整片街区建筑立面）
		for (int i = 0; i < _flashLights.Length; i++)
		{
			var light = new OmniLight3D
			{
				Name = $"ExplosionFlash_{i}",
				Visible = false,
				OmniRange = 95f,
				OmniAttenuation = 1.6f,
				ShadowEnabled = false
			};
			AddChild(light);
			_flashLights[i] = new FlashLightSlot { Light = light };
		}
	}

	private MultiMeshInstance3D CreateCustomPool(string name, Mesh mesh, int capacity, Shader? shader)
	{
		var mmi = new MultiMeshInstance3D { Name = name };
		if (shader != null)
		{
			mmi.MaterialOverride = new ShaderMaterial { Shader = shader };
		}
		mmi.Multimesh = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = false,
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
		var mmi = new MultiMeshInstance3D { Name = name };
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

	public void ResetAll()
	{
		_explosions.Clear();
		_smokePuffs.Clear();
		_sparks.Clear();
		for (int i = 0; i < _flashLights.Length; i++)
		{
			_flashLights[i].Duration = 0f;
			_flashLights[i].Light.Visible = false;
		}
	}

	/// <summary>
	/// 主动在指定世界坐标触发一次华丽爆炸或外星轨道光束（供上帝测试按钮或事件队列调用）
	/// </summary>
	public void SpawnVisualEvent(DisasterVfxType type, float worldX, float worldZ, float groundY, float radius = 24f)
	{
		bool isOrbital = type == DisasterVfxType.OrbitalBeam;
		var pos = new Vector3(worldX, groundY, worldZ);

		_explosions.Add(new ActiveExplosion
		{
			Pos = pos,
			Radius = MathF.Max(10f, radius),
			Age = 0f,
			Duration = isOrbital ? 2.2f : 1.85f,
			Seed = (float)_vfxRng.NextDouble() * 100f,
			IsOrbital = isOrbital
		});

		// 1. 瞬间点亮局部动态点光源照亮周边高楼
		TriggerFlashLight(
			pos + Vector3.Up * (isOrbital ? 16f : 7f),
			isOrbital ? new Color(0.45f, 0.85f, 1.0f) : new Color(1.0f, 0.56f, 0.16f),
			peakEnergy: isOrbital ? 14f : 11f,
			duration: isOrbital ? 1.35f : 0.75f);

		// 2. 炸出 22~30 颗抛物线高速飞溅火星 / 电浆碎片
		int sparkCount = isOrbital ? 28 : 22;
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

		// 3. 炸出 6 团持续升腾扩散的蘑菇黑烟柱
		for (int i = 0; i < 6 && _smokePuffs.Count < 240; i++)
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
				FireBounce = isOrbital ? 0.25f : 0.85f
			});
		}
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

	public void Sync(SimulationEngine engine, float deltaSec)
	{
		_clock += deltaSec;
		var grid = engine.Grid;
		var layout = engine.Layout;

		// 1. 消费模拟层推送的爆炸/轨道光束事件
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

		// 2. 更新动态网格火焰簇、火海余烬与翻滚浓烟
		SyncFireAndGridSmoke(grid, layout, deltaSec);

		// 3. 更新动态爆炸（火球 + 冲击波 + 外星通天光柱）、抛物线火星与动态点光源
		UpdateExplosionsAndBeams(deltaSec);
		UpdateSparks(deltaSec);
		UpdateFlashLights(deltaSec);
	}

	private void SyncFireAndGridSmoke(WorldGridState grid, CityLayout layout, float deltaSec)
	{
		var flameMm = _flameMmi.Multimesh;
		var smokeMm = _smokeMmi.Multimesh;
		var pathMm = _pathogenMmi.Multimesh;

		int flameIdx = 0;
		int smokeIdx = 0;
		int pathIdx = 0;

		float cell = grid.CellSize;
		_emberSpawnAccum += deltaSec;
		bool spawnFireEmbers = _emberSpawnAccum >= 0.09f;
		if (spawnFireEmbers) _emberSpawnAccum = 0f;

		// A. 渲染动态爆炸生成的蘑菇黑烟团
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

			if (smokeIdx < smokeMm.InstanceCount)
			{
				float u = puff.Age / puff.Duration;
				float rad = Mathf.Lerp(puff.StartRadius, puff.EndRadius, MathF.Sqrt(u));
				float alpha = u < 0.15f ? (u / 0.15f) : (1f - (u - 0.15f) / 0.85f);
				float fireBounce = puff.FireBounce * (1f - u);

				var basis = Basis.FromEuler(new Vector3(0f, puff.Seed + puff.Age * 0.4f, 0f)).Scaled(new Vector3(rad, rad * 0.88f, rad));
				smokeMm.SetInstanceTransform(smokeIdx, new Transform3D(basis, puff.Pos));
				smokeMm.SetInstanceCustomData(smokeIdx++, new Color(puff.Seed, fireBounce, 0.92f, alpha));
			}
		}

		// B. 渲染火场网格多簇摇曳烈焰、漂浮余烬与火光反射浓烟
		for (int idx = 0; idx < grid.FireIntensity.Length; idx++)
		{
			float f = grid.FireIntensity[idx];
			float s = grid.SmokeDensity[idx];
			float p = grid.PathogenDensity[idx];
			if (f <= 0.08f && s <= 0.14f && p <= 0.12f) continue;

			var (wx, wz) = grid.CellToWorldCenter(idx);
			float gy = layout.SampleTerrainHeight(wx, wz);

			if (f > 0.08f)
			{
				// 每个着火格摆放 3 簇错落摇曳火舌，形成真实连片火海而非孤立圆锥
				int tongues = f > 0.45f ? 3 : 2;
				for (int t = 0; t < tongues && flameIdx < flameMm.InstanceCount; t++)
				{
					float hSeed = ((idx * 73 + t * 29) % 997) / 997f;
					float ang = hSeed * MathF.PI * 2f;
					float offR = t == 0 ? 0f : cell * (0.20f + 0.16f * hSeed);
					float fx = wx + MathF.Cos(ang) * offR;
					float fz = wz + MathF.Sin(ang) * offR;
					float fgy = layout.SampleTerrainHeight(fx, fz);

					float width = cell * (t == 0 ? 0.56f : 0.38f) * (0.55f + 0.65f * f);
					float height = cell * (t == 0 ? 0.82f : 0.58f) * (0.45f + 0.95f * f);

					var basis = Basis.FromEuler(new Vector3(0f, ang, 0f)).Scaled(new Vector3(width, height, width));
					flameMm.SetInstanceTransform(flameIdx, new Transform3D(basis, new Vector3(fx, fgy + height * 0.45f, fz)));
					flameMm.SetInstanceCustomData(flameIdx++, new Color(hSeed * 30f, 0.6f + f * 0.9f, 1.0f, 0.95f));
				}

				// 从高强度火场持续飘出向上旋转的炽热余烬火星
				if (spawnFireEmbers && f > 0.35f && _sparks.Count < 740 && _vfxRng.NextDouble() < 0.25)
				{
					_sparks.Add(new ActiveSpark
					{
						Pos = new Vector3(wx + (float)(_vfxRng.NextDouble() - 0.5) * cell * 0.6f, gy + 3f, wz + (float)(_vfxRng.NextDouble() - 0.5) * cell * 0.6f),
						Vel = new Vector3(-4.5f + (float)(_vfxRng.NextDouble() - 0.5) * 4f, 6.5f + (float)_vfxRng.NextDouble() * 6f, -2.0f + (float)(_vfxRng.NextDouble() - 0.5) * 4f),
						Age = 0f,
						Duration = 1.4f + (float)_vfxRng.NextDouble() * 1.1f,
						Scale = 0.55f + (float)_vfxRng.NextDouble() * 0.45f,
						IsPlasma = false
					});
				}
			}

			if (s > 0.14f && smokeIdx < smokeMm.InstanceCount)
			{
				// 火灾网格上空双层缓升翻滚烟团，随时间向上循环漂移且底部受火焰照射呈暗红色
				float hSeed = ((idx * 41) % 313) / 313f;
				float driftCycle = (_clock * 0.24f + hSeed) % 1.0f;
				float riseY = 8f + driftCycle * 26f;
				float rad = cell * (0.58f + s * 0.52f) * (0.85f + driftCycle * 0.55f);
				float alpha = MathF.Sin(driftCycle * MathF.PI) * Math.Clamp(s * 0.95f, 0.18f, 0.88f);

				var basis = Basis.FromEuler(new Vector3(0f, hSeed * 6.28f + _clock * 0.2f, 0f)).Scaled(new Vector3(rad, rad * 0.78f, rad));
				smokeMm.SetInstanceTransform(smokeIdx, new Transform3D(basis, new Vector3(wx - driftCycle * 10f, gy + riseY, wz - driftCycle * 4.5f)));
				smokeMm.SetInstanceCustomData(smokeIdx++, new Color(hSeed * 25f, Math.Clamp(f * 1.1f, 0f, 1f), 0.55f, alpha));
			}

			if (p > 0.12f && pathIdx < pathMm.InstanceCount)
			{
				var basis = Basis.Identity.Scaled(new Vector3(cell * 1.05f, 1.2f, cell * 1.05f));
				pathMm.SetInstanceTransform(pathIdx, new Transform3D(basis, new Vector3(wx, gy + 0.8f, wz)));
				pathMm.SetInstanceColor(pathIdx++, new Color(0.45f, 0.92f, 0.22f));
			}
		}

		flameMm.VisibleInstanceCount = flameIdx;
		smokeMm.VisibleInstanceCount = smokeIdx;
		pathMm.VisibleInstanceCount = pathIdx;
	}

	private void UpdateExplosionsAndBeams(float deltaSec)
	{
		var fbMm = _fireballMmi.Multimesh;
		var ringMm = _shockwaveMmi.Multimesh;
		var beamMm = _beamMmi.Multimesh;
		int fbIdx = 0, ringIdx = 0, beamIdx = 0;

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

			if (!ex.IsOrbital)
			{
				// 1. 爆炸主火球（急速膨胀 -> 炽白转金橙转深红余烬镂空消散）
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

				// 2. 贴地高速扩散的冲击波光环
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
				// 外星人轨道高能光束：先 0.3s 收缩锁定环 -> 0.3..1.45s 420m 双层通天光柱 + 扩张等离子冲击波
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

						// 外层青紫霓虹能量光柱
						float outerR = ex.Radius * 0.52f * widthFactor;
						var outerBasis = Basis.Identity.Scaled(new Vector3(outerR, beamH, outerR));
						beamMm.SetInstanceTransform(beamIdx, new Transform3D(outerBasis, ex.Pos + Vector3.Up * (beamH * 0.5f)));
						beamMm.SetInstanceCustomData(beamIdx++, new Color(1.0f, 10.0f, 2.5f, 0.75f * widthFactor));

						// 内层极亮炽白核心光柱
						float innerR = outerR * 0.42f;
						var innerBasis = Basis.Identity.Scaled(new Vector3(innerR, beamH, innerR));
						beamMm.SetInstanceTransform(beamIdx, new Transform3D(innerBasis, ex.Pos + Vector3.Up * (beamH * 0.5f)));
						beamMm.SetInstanceCustomData(beamIdx++, new Color(0.0f, 14.0f, 3.8f, 0.95f * widthFactor));
					}

					// 地面等离子冲击波光环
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

			// 爆炸火星受重力呈抛物线飞溅，火海余烬轻浮缓缓飘升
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
