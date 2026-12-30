using System;
using Core.Simulation.Broadcast;
using Godot;

namespace Engine.Presentation.Camera;

/// <summary>
/// 纯鼠标上帝视角 3D 相机（彻底取消键盘按键，全鼠标单手操作）：
/// - 鼠标左键按住拖拽：抓地式平移地图（所指即所拖，自动适配任意缩放与角度）
/// - 鼠标左键单击：拾取并聚焦最近 NPC（触发 P0 AI 思考）
/// - 鼠标右键 / 中键拖拽：360° 旋转与俯仰
/// - 鼠标滚轮：平滑拉近 / 拉远
/// </summary>
public partial class GodCameraController : Camera3D
{
	public event Action<Vector3>? OnGroundClicked;
	/// <summary>
	/// 当玩家按住左键主动拖拽地图平移时触发，用于自动解除对单个 NPC/KOL 的镜头跟随锁定
	/// </summary>
	public event Action? OnManualPanStarted;

	public Vector3 FocusTarget { get; set; } = Vector3.Zero;
	public float Distance { get; set; } = MiniatureBattlefieldConfig.OverviewZoomMeters;
	public float Yaw { get; set; } = 0.42f;
	public float Pitch { get; set; } = MiniatureBattlefieldConfig.CameraPitchOverview;

	private float _panBound = 900f;
	private bool _orbiting;
	private bool _leftPressed;
	private bool _isDraggingPan;
	private Vector2 _pressPos;
	private Vector2 _lastMousePos;

	// 电影感二阶平滑阻尼速度状态（SmoothDamp 起步柔、落位稳，无机械瞬跳）
	private Vector3 _focusVel;
	private float _distVel;
	private float _pitchVel;
	private float _yawVel;

	// 真实地震 / 陨石撞击 / 近距爆炸触发的阻尼相机震动与 FOV 冲击脉冲（不影响鼠标拖拽 FocusTarget）
	private float _shakeIntensity;
	private float _shakeDuration;
	private float _shakeElapsed;
	private float _shakePhase;
	private float _fovImpulseTargetDeg = MiniatureBattlefieldConfig.TelephotoFovDeg;
	private float _fovImpulseDuration;
	private float _fovImpulseElapsed;

	public override void _Ready()
	{
		// 统一锁定 26° 微缩战场长焦距与 4500m 远裁切面
		Fov = MiniatureBattlefieldConfig.TelephotoFovDeg;
		Far = MiniatureBattlefieldConfig.CameraFarMeters;
		UpdateTransform();
	}

	public void AddShake(float intensity, float duration = 0.65f)
	{
		float clamped = Mathf.Clamp(intensity, 0f, 3.8f);
		if (clamped > _shakeIntensity * (1f - (_shakeDuration > 0.01f ? _shakeElapsed / _shakeDuration : 1f)))
		{
			_shakeIntensity = clamped;
			_shakeDuration = Mathf.Max(0.18f, duration);
			_shakeElapsed = 0f;
		}
	}

	/// <summary>
	/// 演出管线专用衰减相机震动入口（封装 AddShake）
	/// </summary>
	public void TriggerCameraTrauma(float intensity, float durationSec = 0.85f) =>
		AddShake(intensity, durationSec);

	/// <summary>
	/// 演出管线专用长焦 FOV 冲击脉冲（默认 26° → 23.5° → 26° 平滑回弹）
	/// </summary>
	public void TriggerFovImpulse(float targetFovDeg = 23.5f, float durationSec = 0.90f)
	{
		_fovImpulseTargetDeg = Mathf.Clamp(targetFovDeg, 20f, MiniatureBattlefieldConfig.TelephotoFovDeg);
		_fovImpulseDuration = Mathf.Max(0.25f, durationSec);
		_fovImpulseElapsed = 0f;
	}

	public void StepShake(float dt)
	{
		bool changed = false;
		if (_shakeDuration > 0f)
		{
			_shakeElapsed += dt;
			_shakePhase += dt * 42f;
			if (_shakeElapsed >= _shakeDuration)
			{
				_shakeDuration = 0f;
				_shakeIntensity = 0f;
			}
			changed = true;
		}

		if (_fovImpulseDuration > 0f)
		{
			_fovImpulseElapsed += dt;
			float baseFov = MiniatureBattlefieldConfig.TelephotoFovDeg;
			if (_fovImpulseElapsed >= _fovImpulseDuration)
			{
				_fovImpulseDuration = 0f;
				Fov = baseFov;
			}
			else
			{
				float u = _fovImpulseElapsed / _fovImpulseDuration;
				// 前 22% 急速压入目标 FOV，后 78% 优雅回弹至 26°
				float env = u < 0.22f
					? Mathf.Sin((u / 0.22f) * Mathf.Pi * 0.5f)
					: Mathf.Pow(1f - (u - 0.22f) / 0.78f, 2.0f);
				Fov = Mathf.Lerp(baseFov, _fovImpulseTargetDeg, env);
			}
			changed = true;
		}

		if (changed)
			UpdateTransform();
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		if (@event is InputEventMouseButton mb)
		{
			if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
			{
				Distance = Mathf.Clamp(Distance * 0.86f, MiniatureBattlefieldConfig.MinManualZoomMeters, MiniatureBattlefieldConfig.MaxManualZoomMeters);
				UpdateTransform();
			}
			else if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
			{
				Distance = Mathf.Clamp(Distance * 1.14f, MiniatureBattlefieldConfig.MinManualZoomMeters, MiniatureBattlefieldConfig.MaxManualZoomMeters);
				UpdateTransform();
			}
			else if (mb.ButtonIndex is MouseButton.Right or MouseButton.Middle)
			{
				_orbiting = mb.Pressed;
				if (mb.Pressed)
					OnManualPanStarted?.Invoke();
			}
			else if (mb.ButtonIndex == MouseButton.Left)
			{
				if (mb.Pressed)
				{
					_leftPressed = true;
					_isDraggingPan = false;
					_pressPos = mb.Position;
					_lastMousePos = mb.Position;
				}
				else
				{
					// 松开时若未进入拖拽态（位移 < 10px），视为左键单击拾取 NPC（避免单击手抖误触发导播手动退让）
					if (_leftPressed && !_isDraggingPan && mb.Position.DistanceTo(_pressPos) < 10f)
					{
						TryEmitGroundClick(mb.Position);
					}
					_leftPressed = false;
					_isDraggingPan = false;
				}
			}
		}
		else if (@event is InputEventMouseMotion mm)
		{
			if (_orbiting)
			{
				Yaw -= mm.Relative.X * 0.0055f;
				Pitch = Mathf.Clamp(Pitch - mm.Relative.Y * 0.0048f, 0.22f, 1.44f);
				UpdateTransform();
			}
			else if (_leftPressed)
			{
				if (!_isDraggingPan && mm.Position.DistanceTo(_pressPos) >= 10f)
				{
					_isDraggingPan = true;
					OnManualPanStarted?.Invoke();
				}

				if (_isDraggingPan)
				{
					PanByMouseDrag(_lastMousePos, mm.Position, mm.Relative);
				}
				_lastMousePos = mm.Position;
			}
		}
	}

	private void PanByMouseDrag(Vector2 prevScreenPos, Vector2 curScreenPos, Vector2 relativePx)
	{
		float planeY = FocusTarget.Y;
		if (TryIntersectHorizontalPlane(prevScreenPos, planeY, out Vector3 prevHit) &&
			TryIntersectHorizontalPlane(curScreenPos, planeY, out Vector3 curHit))
		{
			Vector3 delta = prevHit - curHit;
			// 限制极端低仰角下的单帧射线位移上限，保持抓地拖拽丝滑稳定
			float maxStep = Mathf.Max(40f, Distance * 0.35f);
			if (delta.LengthSquared() > maxStep * maxStep)
				delta = delta.Normalized() * maxStep;

			FocusTarget = ClampFocusTarget(FocusTarget + new Vector3(delta.X, 0f, delta.Z));
		}
		else
		{
			// 射线近乎平行地面时的安全屏幕空间回退平移（适配 26° 长焦放大系数）
			float scale = Mathf.Max(0.28f, Distance * 0.0038f);
			var forward = new Vector3(-Mathf.Sin(Yaw), 0f, -Mathf.Cos(Yaw));
			var right = new Vector3(Mathf.Cos(Yaw), 0f, -Mathf.Sin(Yaw));
			Vector3 move = (-right * relativePx.X + forward * relativePx.Y) * scale;
			FocusTarget = ClampFocusTarget(FocusTarget + move);
		}

		UpdateTransform();
	}

	private Vector3 ClampFocusTarget(Vector3 target) => new(
		Mathf.Clamp(target.X, -_panBound, _panBound),
		target.Y,
		Mathf.Clamp(target.Z, -_panBound, _panBound)
	);

	public void ResetView(float mapSize)
	{
		_panBound = mapSize * 0.72f;
		FocusTarget = new Vector3(0f, 0f, mapSize * 0.04f);
		Distance = MiniatureBattlefieldConfig.OverviewZoomMeters;
		Yaw = 0.42f;
		Pitch = MiniatureBattlefieldConfig.CameraPitchOverview;
		UpdateTransform();
	}

	/// <summary>
	/// 供 P2 自动导播平滑过渡镜头位置/拉距/俯角（不干扰手动拖拽接管逻辑）
	/// </summary>
	public void SmoothApproach(Vector3 desiredTarget, float desiredDistance, float desiredPitch, float dt, float response = 3.2f)
	{
		float alpha = 1f - Mathf.Exp(-response * Mathf.Max(dt, 0.001f));
		FocusTarget = FocusTarget.Lerp(ClampFocusTarget(desiredTarget), alpha);
		Distance = Mathf.Lerp(Distance, Mathf.Clamp(desiredDistance, MiniatureBattlefieldConfig.MinManualZoomMeters, MiniatureBattlefieldConfig.MaxManualZoomMeters), alpha);
		Pitch = Mathf.Lerp(Pitch, Mathf.Clamp(desiredPitch, 0.28f, 1.38f), alpha);
		UpdateTransform();
	}

	/// <summary>
	/// 供 P2 自动导播同步平滑推进目标、推拉景别、防遮挡俯角与最短圆弧偏航角（零 ±π 翻面眩晕）
	/// </summary>
	public void SmoothApproachWithYaw(Vector3 desiredTarget, float desiredDistance, float desiredPitch, float desiredYaw, float dt, float response = 4.5f, float yawResponse = 3.0f, bool snapFocus = false)
	{
		float alpha = 1f - Mathf.Exp(-response * Mathf.Max(dt, 0.001f));
		float yawAlpha = 1f - Mathf.Exp(-yawResponse * Mathf.Max(dt, 0.001f));
		FocusTarget = snapFocus
			? ClampFocusTarget(desiredTarget)
			: FocusTarget.Lerp(ClampFocusTarget(desiredTarget), alpha);
		Distance = Mathf.Lerp(Distance, Mathf.Clamp(desiredDistance, MiniatureBattlefieldConfig.MinManualZoomMeters, MiniatureBattlefieldConfig.MaxManualZoomMeters), alpha);
		Pitch = Mathf.Lerp(Pitch, Mathf.Clamp(desiredPitch, 0.28f, 1.38f), yawAlpha);
		Yaw = Mathf.LerpAngle(Yaw, desiredYaw, yawAlpha);
		UpdateTransform();
	}

	/// <summary>
	/// 电影感 SmoothDamp 二阶阻尼运镜：切换目标时柔顺加速飞抵、跟拍时零机械抖动、仅在被遮挡时优雅转向
	/// </summary>
	public void SmoothApproachCinematic(
		Vector3 desiredTarget,
		float desiredDistance,
		float desiredPitch,
		float desiredYaw,
		float dt,
		float focusSmoothTime = 0.55f,
		float zoomSmoothTime = 1.05f,
		float angleSmoothTime = 0.72f)
	{
		float safeDt = Mathf.Clamp(dt, 0.001f, 0.05f);
		Vector3 clampedTarget = ClampFocusTarget(desiredTarget);
		float clampedDist = Mathf.Clamp(desiredDistance, MiniatureBattlefieldConfig.MinManualZoomMeters, MiniatureBattlefieldConfig.MaxManualZoomMeters);
		float clampedPitch = Mathf.Clamp(desiredPitch, 0.30f, 1.36f);

		FocusTarget = new Vector3(
			SmoothDampScalar(FocusTarget.X, clampedTarget.X, ref _focusVel.X, focusSmoothTime, safeDt),
			SmoothDampScalar(FocusTarget.Y, clampedTarget.Y, ref _focusVel.Y, focusSmoothTime, safeDt),
			SmoothDampScalar(FocusTarget.Z, clampedTarget.Z, ref _focusVel.Z, focusSmoothTime, safeDt));
		Distance = SmoothDampScalar(Distance, clampedDist, ref _distVel, zoomSmoothTime, safeDt);
		Pitch = SmoothDampScalar(Pitch, clampedPitch, ref _pitchVel, angleSmoothTime, safeDt);

		// 最短圆弧角差展开，避免 ±π 翻面眩晕
		float deltaYaw = Mathf.AngleDifference(Yaw, desiredYaw);
		Yaw = SmoothDampScalar(Yaw, Yaw + deltaYaw, ref _yawVel, angleSmoothTime, safeDt);
		UpdateTransform();
	}

	private static float SmoothDampScalar(float current, float target, ref float velocity, float smoothTime, float dt)
	{
		smoothTime = Mathf.Max(0.05f, smoothTime);
		float omega = 2.0f / smoothTime;
		float x = omega * dt;
		float exp = 1.0f / (1.0f + x + 0.48f * x * x + 0.235f * x * x * x);
		float change = current - target;
		float temp = (velocity + omega * change) * dt;
		velocity = (velocity - omega * temp) * exp;
		return target + (change + temp) * exp;
	}

	public void UpdateTransform()
	{
		Vector3 shakeOffset = Vector3.Zero;
		if (_shakeDuration > 0f && _shakeIntensity > 0.01f)
		{
			float remain = Mathf.Clamp(1f - _shakeElapsed / _shakeDuration, 0f, 1f);
			float amp = _shakeIntensity * remain * remain * Mathf.Clamp(Distance / 160f, 0.35f, 2.2f);
			shakeOffset = new Vector3(
				Mathf.Sin(_shakePhase * 1.13f) * amp,
				Mathf.Cos(_shakePhase * 1.57f) * amp * 0.65f,
				Mathf.Sin(_shakePhase * 0.89f + 1.4f) * amp);
		}

		Vector3 aim = FocusTarget + shakeOffset * 0.55f;
		float x = aim.X + Distance * Mathf.Sin(Pitch) * Mathf.Sin(Yaw);
		float y = aim.Y + Distance * Mathf.Cos(Pitch);
		float z = aim.Z + Distance * Mathf.Sin(Pitch) * Mathf.Cos(Yaw);
		GlobalPosition = new Vector3(x, Mathf.Max(8f, y), z) + shakeOffset;
		LookAt(aim, Vector3.Up);
	}

	private bool TryIntersectHorizontalPlane(Vector2 screenPos, float planeY, out Vector3 hit)
	{
		Vector3 rayOrigin = ProjectRayOrigin(screenPos);
		Vector3 rayDir = ProjectRayNormal(screenPos);
		if (Mathf.Abs(rayDir.Y) < 0.02f)
		{
			hit = Vector3.Zero;
			return false;
		}
		float t = (planeY - rayOrigin.Y) / rayDir.Y;
		if (t <= 0f || t > 6000f)
		{
			hit = Vector3.Zero;
			return false;
		}
		hit = rayOrigin + rayDir * t;
		return true;
	}

	private void TryEmitGroundClick(Vector2 screenPos)
	{
		if (TryIntersectHorizontalPlane(screenPos, FocusTarget.Y, out Vector3 hit))
			OnGroundClicked?.Invoke(hit);
	}
}
