using System;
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
	public float Distance { get; set; } = 360f;
	public float Yaw { get; set; } = 0.42f;
	public float Pitch { get; set; } = 0.86f;

	private float _panBound = 900f;
	private bool _orbiting;
	private bool _leftPressed;
	private bool _isDraggingPan;
	private Vector2 _pressPos;
	private Vector2 _lastMousePos;

	// 真实地震 / 陨石撞击 / 近距爆炸触发的阻尼相机震动（不影响鼠标拖拽 FocusTarget）
	private float _shakeIntensity;
	private float _shakeDuration;
	private float _shakeElapsed;
	private float _shakePhase;

	public override void _Ready()
	{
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

	public void StepShake(float dt)
	{
		if (_shakeDuration <= 0f) return;
		_shakeElapsed += dt;
		_shakePhase += dt * 42f;
		if (_shakeElapsed >= _shakeDuration)
		{
			_shakeDuration = 0f;
			_shakeIntensity = 0f;
		}
		UpdateTransform();
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		if (@event is InputEventMouseButton mb)
		{
			if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
			{
				Distance = Mathf.Clamp(Distance * 0.86f, 12f, 1600f);
				UpdateTransform();
			}
			else if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
			{
				Distance = Mathf.Clamp(Distance * 1.14f, 12f, 1600f);
				UpdateTransform();
			}
			else if (mb.ButtonIndex is MouseButton.Right or MouseButton.Middle)
			{
				_orbiting = mb.Pressed;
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
					// 松开时若未进入拖拽态（位移 < 6px），视为左键单击拾取 NPC
					if (_leftPressed && !_isDraggingPan && mb.Position.DistanceTo(_pressPos) < 6f)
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
				if (!_isDraggingPan && mm.Position.DistanceTo(_pressPos) >= 6f)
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
			// 射线近乎平行地面时的安全屏幕空间回退平移
			float scale = Mathf.Max(0.15f, Distance * 0.0022f);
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
		_panBound = mapSize * 0.62f;
		FocusTarget = new Vector3(0f, 0f, mapSize * 0.06f);
		Distance = mapSize * 0.36f;
		Yaw = 0.42f;
		Pitch = 0.86f;
		UpdateTransform();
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
