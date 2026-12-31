using System;
using System.Collections.Generic;
using System.IO;
using Godot;

namespace Engine.Presentation.Audio;

/// <summary>
/// CC0 轻量音频管理器（Phase 1 首期方案：环境底噪 + 可选循环 BGM + 关键事件音效，彻底放弃全员实时 TTS）：
/// - 优先从运行目录外置 Assets/Audio/ 热加载 .ogg（推荐，Godot 4 跨平台导出最稳）并兼容 .wav 回退（免重导 .pck，严格受 docs/asset-license-ledger.md CC0 台账约束）；
/// - 覆盖常驻底噪 ambient_city、可选双阶段循环 BGM（bgm_tension_loop / bgm_calamity_loop）与 6 个事件音效：
///   alarm / onset_impact / kaiju_roar / clue_cleared / victory_cheer / alert_ping；
/// - 未放置音频文件时静默安全降级，绝不抛异常或阻塞纯 CPU 容器推流（PulseAudio 虚拟声卡照常工作）。
/// </summary>
public partial class BroadcastAudioManager : Node
{
	private AudioStreamPlayer? _ambientPlayer;
	private AudioStreamPlayer? _bgmTensionPlayer;
	private AudioStreamPlayer? _bgmCalamityPlayer;
	private bool _isCalamityPhase;
	private readonly Dictionary<string, AudioStreamPlayer> _sfxPlayers = new(StringComparer.OrdinalIgnoreCase);

	public bool IsMuted { get; private set; }
	public int LoadedClipCount =>
		_sfxPlayers.Count
		+ (_ambientPlayer?.Stream != null ? 1 : 0)
		+ (_bgmTensionPlayer?.Stream != null ? 1 : 0)
		+ (_bgmCalamityPlayer?.Stream != null ? 1 : 0);

	public void Initialize(string? baseDir)
	{
		string? audioDir = ResolveAudioDir(baseDir);
		if (string.IsNullOrEmpty(audioDir))
		{
			GD.PushWarning($"[BroadcastAudioManager] 未找到音频目录 (baseDir={baseDir}, exeDir={OS.GetExecutablePath().GetBaseDir()})");
			return;
		}

		// 注：Assets/Audio/*.ogg 已由 FFmpeg loudnorm 完成响度分层（ambient -28 / tension -26 / calamity -24 / sfx -14~-18 LUFS），
		// 切勿再叠加 -10/-8 dB 大幅衰减（否则实测仅 -37 dB，普通 Windows 外放几乎听不见）；此处仅做轻度增益平衡。
		_ambientPlayer = new AudioStreamPlayer { Name = "AmbientBed", VolumeDb = 3.0f };
		AddChild(_ambientPlayer);
		if (!TryLoadLoopClip(audioDir, "ambient_city", _ambientPlayer))
		{
			_ambientPlayer.QueueFree();
			_ambientPlayer = null;
		}

		// 可选 BGM（文件存在即自动无缝循环播放；缺文件静默跳过，零报错）
		_bgmTensionPlayer = new AudioStreamPlayer { Name = "BgmTensionLoop", VolumeDb = 4.0f };
		AddChild(_bgmTensionPlayer);
		if (!TryLoadLoopClip(audioDir, "bgm_tension_loop", _bgmTensionPlayer))
		{
			_bgmTensionPlayer.QueueFree();
			_bgmTensionPlayer = null;
		}

		_bgmCalamityPlayer = new AudioStreamPlayer { Name = "BgmCalamityLoop", VolumeDb = 3.0f };
		AddChild(_bgmCalamityPlayer);
		if (!TryLoadLoopClip(audioDir, "bgm_calamity_loop", _bgmCalamityPlayer))
		{
			_bgmCalamityPlayer.QueueFree();
			_bgmCalamityPlayer = null;
		}

		string[] sfxKeys = { "alarm", "onset_impact", "kaiju_roar", "clue_cleared", "victory_cheer", "alert_ping" };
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

		if (!IsMuted)
		{
			if (_ambientPlayer?.Stream != null)
				_ambientPlayer.Play();
			SyncBgmPlayback();
		}

		GD.Print(
			$"[BroadcastAudioManager] 就绪: dir={audioDir} | loaded={LoadedClipCount} | " +
			$"ambient={(_ambientPlayer != null ? $"ok({(_ambientPlayer.Playing ? "playing" : "stopped")})" : "none")} | " +
			$"bgmTension={(_bgmTensionPlayer != null ? $"ok({(_bgmTensionPlayer.Playing ? "playing" : "stopped")})" : "none")} | " +
			$"bgmCalamity={(_bgmCalamityPlayer != null ? "ok" : "none")} | sfx={_sfxPlayers.Count}");
	}

	/// <summary>
	/// 切换灾前解谜 / 灾爆高潮循环 BGM 阶段（已处于目标阶段时幂等跳过，避免重头播放）
	/// </summary>
	public void SetBgmPhase(bool isCalamity)
	{
		if (_isCalamityPhase == isCalamity) return;
		_isCalamityPhase = isCalamity;
		SyncBgmPlayback();
	}

	public void SetMuted(bool muted)
	{
		IsMuted = muted;
		if (_ambientPlayer != null)
			_ambientPlayer.StreamPaused = muted;
		if (_bgmTensionPlayer != null)
			_bgmTensionPlayer.StreamPaused = muted;
		if (_bgmCalamityPlayer != null)
			_bgmCalamityPlayer.StreamPaused = muted;
	}

	public void PlayEventSfx(string key)
	{
		if (IsMuted || !_sfxPlayers.TryGetValue(key, out var player) || player.Stream == null)
			return;
		player.Play();
	}

	private void SyncBgmPlayback()
	{
		if (IsMuted) return;

		var active = _isCalamityPhase ? _bgmCalamityPlayer : _bgmTensionPlayer;
		var inactive = _isCalamityPhase ? _bgmTensionPlayer : _bgmCalamityPlayer;

		if (inactive != null && inactive.Playing)
			inactive.Stop();

		if (active?.Stream != null && !active.Playing)
			active.Play();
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
