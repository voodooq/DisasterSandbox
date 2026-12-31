using System;
using System.Collections.Generic;
using System.IO;
using Godot;

namespace Engine.Presentation.Audio;

public enum BgmPhase : byte
{
	Calm = 0,     // 前期舒缓柔和背景乐（T > 8.0h 或满破大捷）
	Tension = 1,  // 临爆前紧迫预警乐（0 < T <= 8.0h）
	Calamity = 2  // 灾爆高潮史诗配乐（T <= 0h）
}

public enum AmbientSceneKind : byte
{
	City = 0,     // 城区街道（ambient_city）
	Coast = 1,    // 东南海湾沿岸（ambient_coast）
	Mountain = 2, // 北山/旷野/高台停机坪（ambient_mountain）
	Indoor = 3,   // 室内/超市/医院/资料馆/地堡（ambient_indoor）
	Disaster = 4  // 灾爆/火海/危区（ambient_disaster）
}

/// <summary>
/// CC0 轻量音频管理器（Phase 1 首期方案：5 大场景自适应白噪音 + 三段式循环 BGM + 关键事件音效，彻底放弃全员实时 TTS）：
/// - 优先从运行目录外置 Assets/Audio/ 热加载 .ogg（推荐，Godot 4 跨平台导出最稳）并兼容 .wav 回退（免重导 .pck，严格受 docs/asset-license-ledger.md CC0 台账约束）；
/// - 开场预加载阶段环境白噪音保持正常温润电平，进入正式推演后自动下调，并随镜头/人物所处环境平滑交叉淡入淡出切换不同白噪音；
/// - 未放置某分场景音频时平滑回退 ambient_city，绝不抛异常或阻塞纯 CPU 容器推流。
/// </summary>
public partial class BroadcastAudioManager : Node
{
	private const float CalmTargetDb = 3.5f;
	private const float TensionTargetDb = 3.5f;
	private const float CalamityTargetDb = 3.0f;
	private const float AmbientLoadingDb = -1.0f;
	private const float AmbientInGameDb = -6.5f;
	private const float AmbientIndoorInGameDb = -8.5f;
	private const float AmbientDisasterInGameDb = -4.5f;
	private const float SilentDb = -42.0f;

	private readonly Dictionary<AmbientSceneKind, AudioStreamPlayer> _ambientPlayers = new();
	private AmbientSceneKind _ambientScene = AmbientSceneKind.City;
	private bool _isLoadingPhase = true;
	private AudioStreamPlayer? _bgmCalmPlayer;
	private AudioStreamPlayer? _bgmTensionPlayer;
	private AudioStreamPlayer? _bgmCalamityPlayer;
	private AudioStreamPlayer? _heliTakeoffPlayer;
	private BgmPhase _bgmPhase = BgmPhase.Calm;
	private string? _activeVehicleKey;
	private float _heliTakeoffBaseDb = 2.0f;
	private readonly Dictionary<string, AudioStreamPlayer> _sfxPlayers = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, AudioStreamPlayer> _vehiclePlayers = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, float> _vehicleTargetGainDb = new(StringComparer.OrdinalIgnoreCase);

	public bool IsMuted { get; private set; }
	public int LoadedClipCount =>
		_sfxPlayers.Count
		+ _vehiclePlayers.Count
		+ _ambientPlayers.Count
		+ (_bgmCalmPlayer?.Stream != null ? 1 : 0)
		+ (_bgmTensionPlayer?.Stream != null ? 1 : 0)
		+ (_bgmCalamityPlayer?.Stream != null ? 1 : 0)
		+ (_heliTakeoffPlayer?.Stream != null ? 1 : 0);

	public void Initialize(string? baseDir)
	{
		string? audioDir = ResolveAudioDir(baseDir);
		if (string.IsNullOrEmpty(audioDir))
		{
			GD.PushWarning($"[BroadcastAudioManager] 未找到音频目录 (baseDir={baseDir}, exeDir={OS.GetExecutablePath().GetBaseDir()})");
			return;
		}

		// 5 大场景自适应白噪音（均已 loudnorm 分层至 -28~-33 LUFS）：加载期温和正常（-1 dB），进正式游戏自动压小（-6.5/-8.5 dB）不压过柔和 BGM 与互动音效
		(AmbientSceneKind Kind, string Stem)[] ambientDefs =
		{
			(AmbientSceneKind.City, "ambient_city"),
			(AmbientSceneKind.Coast, "ambient_coast"),
			(AmbientSceneKind.Mountain, "ambient_mountain"),
			(AmbientSceneKind.Indoor, "ambient_indoor"),
			(AmbientSceneKind.Disaster, "ambient_disaster")
		};
		for (int i = 0; i < ambientDefs.Length; i++)
		{
			var (kind, stem) = ambientDefs[i];
			var ap = new AudioStreamPlayer { Name = $"Ambient_{stem}", VolumeDb = kind == AmbientSceneKind.City ? AmbientLoadingDb : SilentDb };
			AddChild(ap);
			if (TryLoadLoopClip(audioDir, stem, ap))
				_ambientPlayers[kind] = ap;
			else
				ap.QueueFree();
		}

		// 三段式循环 BGM：前期柔和舒畅（bgm_calm_loop） → 临爆紧迫预警（bgm_tension_loop） → 灾爆高潮（bgm_calamity_loop）
		_bgmCalmPlayer = new AudioStreamPlayer { Name = "BgmCalmLoop", VolumeDb = CalmTargetDb };
		AddChild(_bgmCalmPlayer);
		if (!TryLoadLoopClip(audioDir, "bgm_calm_loop", _bgmCalmPlayer))
		{
			_bgmCalmPlayer.QueueFree();
			_bgmCalmPlayer = null;
		}

		_bgmTensionPlayer = new AudioStreamPlayer { Name = "BgmTensionLoop", VolumeDb = _bgmCalmPlayer != null ? SilentDb : TensionTargetDb };
		AddChild(_bgmTensionPlayer);
		if (!TryLoadLoopClip(audioDir, "bgm_tension_loop", _bgmTensionPlayer))
		{
			_bgmTensionPlayer.QueueFree();
			_bgmTensionPlayer = null;
		}

		_bgmCalamityPlayer = new AudioStreamPlayer { Name = "BgmCalamityLoop", VolumeDb = SilentDb };
		AddChild(_bgmCalamityPlayer);
		if (!TryLoadLoopClip(audioDir, "bgm_calamity_loop", _bgmCalamityPlayer))
		{
			_bgmCalamityPlayer.QueueFree();
			_bgmCalamityPlayer = null;
		}

		string[] sfxKeys = { "alarm", "onset_impact", "kaiju_roar", "clue_cleared", "victory_cheer", "defeat_sting", "alert_ping" };
		for (int i = 0; i < sfxKeys.Length; i++)
		{
			string key = sfxKeys[i];
			var player = new AudioStreamPlayer { Name = $"Sfx_{key}", VolumeDb = 0.0f };
			if (TryLoadClip(Path.Combine(audioDir, $"{key}.ogg"), player, loop: false) ||
			    TryLoadClip(Path.Combine(audioDir, $"{key}.wav"), player, loop: false))
			{
				AddChild(player);
				_sfxPlayers[key] = player;
			}
			else
			{
				player.Free();
			}
		}

		string[] vehKeys = { "veh_car_loop", "veh_suv_loop", "veh_van_loop", "veh_emergency_loop" };
		for (int i = 0; i < vehKeys.Length; i++)
		{
			string vk = vehKeys[i];
			var vp = new AudioStreamPlayer { Name = $"Veh_{vk}", VolumeDb = -40f };
			if (TryLoadLoopClip(audioDir, vk, vp))
			{
				AddChild(vp);
				_vehiclePlayers[vk] = vp;
				_vehicleTargetGainDb[vk] = vk == "veh_emergency_loop" ? 1.5f : 0.0f;
			}
			else
			{
				vp.Free();
			}
		}

		_heliTakeoffPlayer = new AudioStreamPlayer { Name = "Sfx_heli_takeoff", VolumeDb = _heliTakeoffBaseDb };
		AddChild(_heliTakeoffPlayer);
		if (!TryLoadClip(Path.Combine(audioDir, "heli_takeoff.ogg"), _heliTakeoffPlayer, loop: false)
		    && !TryLoadClip(Path.Combine(audioDir, "heli_takeoff.wav"), _heliTakeoffPlayer, loop: false))
		{
			_heliTakeoffPlayer.QueueFree();
			_heliTakeoffPlayer = null;
		}

		if (!IsMuted)
		{
			SyncAmbientPlayback();
			SyncBgmPlayback();
		}

		GD.Print(
			$"[BroadcastAudioManager] 就绪: dir={audioDir} | loaded={LoadedClipCount} | " +
			$"ambients={_ambientPlayers.Count} | " +
			$"bgmCalm={(_bgmCalmPlayer != null ? $"ok({(_bgmCalmPlayer.Playing ? "playing" : "stopped")})" : "none")} | " +
			$"bgmTension={(_bgmTensionPlayer != null ? $"ok({(_bgmTensionPlayer.Playing ? "playing" : "stopped")})" : "none")} | " +
			$"bgmCalamity={(_bgmCalamityPlayer != null ? "ok" : "none")} | sfx={_sfxPlayers.Count} | veh={_vehiclePlayers.Count} | heli={(_heliTakeoffPlayer != null ? "ok" : "none")}");
	}

	public override void _Process(double delta)
	{
		if (IsMuted) return;
		float dt = Math.Clamp((float)delta, 0.001f, 0.25f);
		float blend = 1f - MathF.Exp(-2.2f * dt); // 约 1.8s 柔和交叉淡入淡出，彻底消除切歌与场景白噪音咔哒声
		AudioStreamPlayer? target = ResolveActiveBgmPlayer();

		FadeBgmSlot(_bgmCalmPlayer, target == _bgmCalmPlayer, CalmTargetDb, blend);
		FadeBgmSlot(_bgmTensionPlayer, target == _bgmTensionPlayer, TensionTargetDb, blend);
		FadeBgmSlot(_bgmCalamityPlayer, target == _bgmCalamityPlayer, CalamityTargetDb, blend);

		// 5 大场景白噪音平滑交叉淡化与加载/正式期音量切换
		AudioStreamPlayer? targetAmbient = ResolveActiveAmbientPlayer();
		float targetAmbDb = _isLoadingPhase
			? AmbientLoadingDb
			: (_ambientScene switch
			{
				AmbientSceneKind.Indoor => AmbientIndoorInGameDb,
				AmbientSceneKind.Disaster => AmbientDisasterInGameDb,
				_ => AmbientInGameDb
			});
		foreach (var kv in _ambientPlayers)
			FadeBgmSlot(kv.Value, kv.Value == targetAmbient, targetAmbDb, blend);
	}

	/// <summary>
	/// 切换当前镜头/焦点所处的环境白噪音场景及是否处于开场预加载阶段（加载期正常、进正式游戏后柔和压低）
	/// </summary>
	public void SetAmbientScene(AmbientSceneKind scene, bool isLoadingPhase)
	{
		if (_ambientScene == scene && _isLoadingPhase == isLoadingPhase) return;
		_ambientScene = scene;
		_isLoadingPhase = isLoadingPhase;
		SyncAmbientPlayback();
	}

	/// <summary>
	/// 兼容旧双阶段开关：灾爆时切至 Calamity，其余按 Calm 柔和音乐处理
	/// </summary>
	public void SetBgmPhase(bool isCalamity) =>
		SetBgmStage(isCalamity ? BgmPhase.Calamity : BgmPhase.Calm);

	/// <summary>
	/// 三段式平滑切换 BGM 阶段（Calm 舒缓破局 → Tension 临爆紧迫 → Calamity 灾爆高潮）
	/// </summary>
	public void SetBgmStage(BgmPhase phase)
	{
		if (_bgmPhase == phase) return;
		_bgmPhase = phase;
		SyncBgmPlayback();
	}

	public void SetMuted(bool muted)
	{
		IsMuted = muted;
		foreach (var ap in _ambientPlayers.Values)
			ap.StreamPaused = muted;
		if (_bgmCalmPlayer != null)
			_bgmCalmPlayer.StreamPaused = muted;
		if (_bgmTensionPlayer != null)
			_bgmTensionPlayer.StreamPaused = muted;
		if (_bgmCalamityPlayer != null)
			_bgmCalamityPlayer.StreamPaused = muted;
		if (_heliTakeoffPlayer != null)
			_heliTakeoffPlayer.StreamPaused = muted;
		foreach (var vp in _vehiclePlayers.Values)
			vp.StreamPaused = muted;
	}

	/// <summary>
	/// 聚焦不同载具时平滑切换引擎/警笛循环音轨并随车速调整音高；传 null 时平滑淡出停播
	/// </summary>
	public void SetFocusedVehicleAudio(string? vehicleLoopKey, float speedRatio, float dtSec)
	{
		_activeVehicleKey = string.IsNullOrWhiteSpace(vehicleLoopKey) ? null : vehicleLoopKey;
		float clampedDt = Math.Clamp(dtSec, 0.001f, 0.25f);
		float blend = 1f - MathF.Exp(-7.5f * clampedDt);
		float targetPitch = Mathf.Clamp(0.88f + speedRatio * 0.30f, 0.85f, 1.22f);

		foreach (var kv in _vehiclePlayers)
		{
			var vp = kv.Value;
			bool isActive = !IsMuted && _activeVehicleKey != null && string.Equals(kv.Key, _activeVehicleKey, StringComparison.OrdinalIgnoreCase);
			float goalDb = isActive ? _vehicleTargetGainDb.GetValueOrDefault(kv.Key, 0.0f) : -42.0f;
			if (isActive && !vp.Playing)
			{
				vp.VolumeDb = -36.0f;
				vp.Play();
			}
			vp.VolumeDb = Mathf.Lerp(vp.VolumeDb, goalDb, blend);
			if (isActive)
				vp.PitchScale = Mathf.Lerp(vp.PitchScale, targetPitch, blend);
			else if (vp.Playing && vp.VolumeDb <= -38.0f)
				vp.Stop();
		}
	}

	/// <summary>
	/// 触发直升机起飞螺旋桨音效，并初始化为近距高音量
	/// </summary>
	public void PlayHeliTakeoff()
	{
		if (IsMuted || _heliTakeoffPlayer?.Stream == null) return;
		_heliTakeoffPlayer.VolumeDb = _heliTakeoffBaseDb;
		_heliTakeoffPlayer.PitchScale = 1.06f;
		_heliTakeoffPlayer.Play();
	}

	/// <summary>
	/// 按起飞离场进度 (0→1) 实时做螺旋桨音量由近及远衰减与多普勒降调
	/// </summary>
	public void UpdateHeliTakeoffDistance(float progress01)
	{
		if (_heliTakeoffPlayer == null || !_heliTakeoffPlayer.Playing) return;
		float t = Math.Clamp(progress01, 0f, 1f);
		// 前 20% 保持强劲贴近起飞轰鸣，随后随距离平方衰减淡入远方天际
		float falloff = t <= 0.18f ? 0f : (t - 0.18f) / 0.82f;
		float curved = falloff * falloff;
		_heliTakeoffPlayer.VolumeDb = Mathf.Lerp(_heliTakeoffBaseDb, -30.0f, curved);
		_heliTakeoffPlayer.PitchScale = Mathf.Lerp(1.06f, 0.84f, t);
	}

	public void PlayEventSfx(string key)
	{
		if (IsMuted || !_sfxPlayers.TryGetValue(key, out var player) || player.Stream == null)
			return;
		player.Play();
	}

	private AudioStreamPlayer? ResolveActiveAmbientPlayer()
	{
		if (_ambientPlayers.TryGetValue(_ambientScene, out var p)) return p;
		if (_ambientPlayers.TryGetValue(AmbientSceneKind.City, out var city)) return city;
		foreach (var ap in _ambientPlayers.Values) return ap;
		return null;
	}

	private void SyncAmbientPlayback()
	{
		if (IsMuted) return;
		var active = ResolveActiveAmbientPlayer();
		if (active?.Stream != null && !active.Playing)
		{
			active.VolumeDb = _isLoadingPhase ? AmbientLoadingDb : -26.0f;
			active.Play();
		}
	}

	private AudioStreamPlayer? ResolveActiveBgmPlayer() => _bgmPhase switch
	{
		BgmPhase.Calamity => _bgmCalamityPlayer ?? _bgmTensionPlayer ?? _bgmCalmPlayer,
		BgmPhase.Tension  => _bgmTensionPlayer ?? _bgmCalmPlayer ?? _bgmCalamityPlayer,
		_                 => _bgmCalmPlayer ?? _bgmTensionPlayer ?? _bgmCalamityPlayer
	};

	private static void FadeBgmSlot(AudioStreamPlayer? player, bool isTarget, float targetDb, float blend)
	{
		if (player?.Stream == null) return;
		if (isTarget)
		{
			if (!player.Playing)
			{
				player.VolumeDb = -28.0f;
				player.Play();
			}
			player.VolumeDb = Mathf.Lerp(player.VolumeDb, targetDb, blend);
		}
		else if (player.Playing)
		{
			player.VolumeDb = Mathf.Lerp(player.VolumeDb, SilentDb, blend);
			if (player.VolumeDb <= -38.0f)
				player.Stop();
		}
	}

	private void SyncBgmPlayback()
	{
		if (IsMuted) return;
		var active = ResolveActiveBgmPlayer();
		if (active?.Stream != null && !active.Playing)
		{
			active.VolumeDb = -24.0f;
			active.Play();
		}
	}

	private static string? ResolveAudioDir(string? baseDir)
	{
		string[] candidates =
		{
			string.IsNullOrWhiteSpace(baseDir) ? string.Empty : Path.Combine(baseDir, "Assets", "Audio"),
			Path.Combine(OS.GetExecutablePath().GetBaseDir(), "Assets", "Audio"),
			Path.Combine(Directory.GetCurrentDirectory(), "Assets", "Audio"),
			Path.Combine(ProjectSettings.GlobalizePath("res://"), "Assets", "Audio")
		};
		for (int i = 0; i < candidates.Length; i++)
		{
			string dir = candidates[i];
			if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
				return Path.GetFullPath(dir);
		}
		return null;
	}

	private static bool TryLoadLoopClip(string audioDir, string stem, AudioStreamPlayer target)
	{
		return TryLoadClip(Path.Combine(audioDir, $"{stem}.ogg"), target, loop: true)
			|| TryLoadClip(Path.Combine(audioDir, $"{stem}.wav"), target, loop: true);
	}

	private static bool TryLoadClip(string fullPath, AudioStreamPlayer target, bool loop)
	{
		try
		{
			if (!File.Exists(fullPath)) return false;
			if (fullPath.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase))
			{
				var ogg = AudioStreamOggVorbis.LoadFromFile(fullPath);
				if (ogg == null) return false;
				ogg.Loop = loop;
				target.Stream = ogg;
				return true;
			}
			if (fullPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
			{
				var wav = AudioStreamWav.LoadFromFile(fullPath);
				if (wav == null) return false;
				if (loop)
					wav.LoopMode = AudioStreamWav.LoopModeEnum.Forward;
				target.Stream = wav;
				return true;
			}
		}
		catch (Exception ex)
		{
			GD.PushWarning($"[BroadcastAudioManager] 加载音频失败 ({Path.GetFileName(fullPath)}): {ex.Message}");
		}
		return false;
	}
}
