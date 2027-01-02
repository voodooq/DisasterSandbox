using System;
using Core.Simulation.Broadcast;
using Godot;

namespace Engine.Presentation.UI;

/// <summary>
/// 局间自动复盘幕间覆盖层（纯 2D Control 节点，零 .gdshader，1280×720 / 1920×1080 自适应）：
/// - 仅在 AUTO_NEXT_ROUND=1 观演直播局末触发，保留背景废墟/烟花慢摇镜头；
/// - 展示结局定性、存活率与耗时、MVP 市民与功绩、Top 3 关键转折点、火种归档摘要与底部倒计时进度条。
/// </summary>
public sealed class IntermissionRecapOverlay
{
	private readonly ColorRect _backdrop;
	private readonly PanelContainer _card;
	private readonly ColorRect _topAccent;
	private readonly Label _lblKicker;
	private readonly Label _lblOutcome;
	private readonly Label _lblStats;
	private readonly Label _lblMvp;
	private readonly Label[] _lblTurningPoints = new Label[3];
	private readonly Label _lblRelic;
	private readonly ProgressBar _progressBar;
	private readonly Label _lblCountdown;
	private readonly Button _btnStay;

	private float _totalDurationSec = 25f;
	private int _nextGeneration = 2;

	public bool Visible => _backdrop.Visible;

	public IntermissionRecapOverlay(CanvasLayer parentCanvas, Theme hudTheme, Action? onStayForReview = null)
	{
		_backdrop = new ColorRect
		{
			Name = "IntermissionRecapOverlay",
			Theme = hudTheme,
			Color = new Color(0.03f, 0.05f, 0.09f, 0.68f),
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f,
			Visible = false,
			MouseFilter = Control.MouseFilterEnum.Stop
		};
		parentCanvas.AddChild(_backdrop);

		var center = new CenterContainer
		{
			AnchorLeft = 0f, AnchorTop = 0f, AnchorRight = 1f, AnchorBottom = 1f,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_backdrop.AddChild(center);

		_card = new PanelContainer
		{
			CustomMinimumSize = new Vector2(740f, 0f),
			MouseFilter = Control.MouseFilterEnum.Stop
		};
		_card.AddThemeStyleboxOverride("panel", MakeCardStyle(new Color(0.95f, 0.78f, 0.30f, 0.85f)));
		center.AddChild(_card);

		var vbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		vbox.AddThemeConstantOverride("separation", 10);
		_card.AddChild(vbox);

		_topAccent = new ColorRect
		{
			Color = new Color(1.0f, 0.82f, 0.28f, 0.95f),
			CustomMinimumSize = new Vector2(0f, 3f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		vbox.AddChild(_topAccent);

		_lblKicker = MakeLabel("第 1 代 · 终局复盘", 13, new Color(0.98f, 0.84f, 0.42f));
		_lblKicker.HorizontalAlignment = HorizontalAlignment.Center;
		vbox.AddChild(_lblKicker);

		_lblOutcome = MakeLabel("化解危机", 34, new Color(1.0f, 0.96f, 0.78f));
		_lblOutcome.HorizontalAlignment = HorizontalAlignment.Center;
		vbox.AddChild(_lblOutcome);

		_lblStats = MakeLabel("存活 0/0 (0%) · 局内 T+0.0h · 耗时 0.0 分钟", 14, new Color(0.84f, 0.91f, 0.98f));
		_lblStats.HorizontalAlignment = HorizontalAlignment.Center;
		vbox.AddChild(_lblStats);

		vbox.AddChild(MakeDivider());

		var mvpHeader = MakeLabel("本局 MVP 市民", 13, new Color(0.56f, 0.88f, 1.0f));
		vbox.AddChild(mvpHeader);

		_lblMvp = MakeLabel("暂无记录", 15, new Color(0.96f, 0.98f, 1.0f));
		_lblMvp.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		vbox.AddChild(_lblMvp);

		vbox.AddChild(MakeDivider());

		var tpHeader = MakeLabel("Top 3 关键转折点", 13, new Color(1.0f, 0.74f, 0.42f));
		vbox.AddChild(tpHeader);

		for (int i = 0; i < _lblTurningPoints.Length; i++)
		{
			var tp = MakeLabel("", 13, new Color(0.88f, 0.92f, 0.97f));
			tp.AutowrapMode = TextServer.AutowrapMode.WordSmart;
			tp.Visible = false;
			vbox.AddChild(tp);
			_lblTurningPoints[i] = tp;
		}

		vbox.AddChild(MakeDivider());

		_lblRelic = MakeLabel("本局暂无新增传世遗物", 13, new Color(0.62f, 0.95f, 0.78f));
		_lblRelic.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		vbox.AddChild(_lblRelic);

		_progressBar = new ProgressBar
		{
			MinValue = 0,
			MaxValue = 100,
			Value = 100,
			ShowPercentage = false,
			CustomMinimumSize = new Vector2(0f, 8f),
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		_progressBar.AddThemeStyleboxOverride("background", MakeBarStyle(new Color(0.14f, 0.20f, 0.30f, 0.92f)));
		_progressBar.AddThemeStyleboxOverride("fill", MakeBarStyle(new Color(0.24f, 0.80f, 0.98f, 0.96f)));
		vbox.AddChild(_progressBar);

		var footerRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
		footerRow.AddThemeConstantOverride("separation", 12);
		vbox.AddChild(footerRow);

		_lblCountdown = MakeLabel("25 秒后进入第 2 代", 14, new Color(0.95f, 0.97f, 1.0f));
		_lblCountdown.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		footerRow.AddChild(_lblCountdown);

		_btnStay = new Button
		{
			Text = "留停复盘",
			CustomMinimumSize = new Vector2(104f, 30f),
			FocusMode = Control.FocusModeEnum.None,
			Visible = onStayForReview != null
		};
		if (onStayForReview != null)
		{
			_btnStay.Pressed += () =>
			{
				HideOverlay();
				onStayForReview();
			};
		}
		footerRow.AddChild(_btnStay);
	}

	public void ShowRecap(RunRecapSnapshot recap, float durationSec)
	{
		_totalDurationSec = MathF.Max(1f, durationSec);
		_nextGeneration = Math.Max(2, recap.Generation + 1);

		Color accent;
		if (recap.IsVictory)
		{
			accent = new Color(1.0f, 0.84f, 0.28f, 0.95f);
			_lblOutcome.AddThemeColorOverride("font_color", new Color(1.0f, 0.96f, 0.72f));
			_progressBar.AddThemeStyleboxOverride("fill", MakeBarStyle(new Color(1.0f, 0.82f, 0.28f, 0.95f)));
		}
		else if (recap.AliveCount > 0)
		{
			accent = new Color(0.32f, 0.76f, 1.0f, 0.95f);
			_lblOutcome.AddThemeColorOverride("font_color", new Color(0.84f, 0.95f, 1.0f));
			_progressBar.AddThemeStyleboxOverride("fill", MakeBarStyle(new Color(0.28f, 0.76f, 1.0f, 0.95f)));
		}
		else
		{
			accent = new Color(1.0f, 0.36f, 0.30f, 0.95f);
			_lblOutcome.AddThemeColorOverride("font_color", new Color(1.0f, 0.84f, 0.80f));
			_progressBar.AddThemeStyleboxOverride("fill", MakeBarStyle(new Color(1.0f, 0.38f, 0.32f, 0.95f)));
		}

		_topAccent.Color = accent;
		_card.AddThemeStyleboxOverride("panel", MakeCardStyle(accent));
		_lblKicker.Text = $"第 {recap.Generation} 代 · 终局复盘";
		_lblOutcome.Text = recap.OutcomeTitle;
		_lblStats.Text = $"存活 {recap.AliveCount}/{recap.TotalPopulation}（{recap.SurvivalRatePct:F0}%） · 局内 T+{recap.ElapsedSimHours:F1}h · 耗时 {recap.RealDurationMinutes:F1} 分钟";

		_lblMvp.Text = recap.Mvp != null
			? $"{recap.Mvp.Occupation}{recap.Mvp.Name} — {recap.Mvp.Achievement}"
			: "本局暂无 MVP 记录";

		for (int i = 0; i < _lblTurningPoints.Length; i++)
		{
			if (i < recap.TurningPoints.Count)
			{
				var tp = recap.TurningPoints[i];
				_lblTurningPoints[i].Text = $"{i + 1}. [{tp.TimeLabel}] {tp.Summary}";
				_lblTurningPoints[i].Visible = true;
			}
			else
			{
				_lblTurningPoints[i].Visible = false;
			}
		}
		if (recap.TurningPoints.Count == 0)
		{
			_lblTurningPoints[0].Text = "本局局势平缓落幕，无重大额外转折记录";
			_lblTurningPoints[0].Visible = true;
		}

		_lblRelic.Text = recap.RelicSummaryText;
		UpdateCountdown(durationSec);
		_backdrop.Visible = true;
	}

	public void UpdateCountdown(float remainSec)
	{
		if (!_backdrop.Visible) return;
		float clamped = MathF.Max(0f, remainSec);
		int secs = Math.Max(0, (int)MathF.Ceiling(clamped));
		float ratio = _totalDurationSec > 0.01f ? Math.Clamp(clamped / _totalDurationSec, 0f, 1f) : 0f;
		_progressBar.Value = ratio * 100f;
		_lblCountdown.Text = secs > 0
			? $"{secs} 秒后进入第 {_nextGeneration} 代"
			: $"正在加载第 {_nextGeneration} 代...";
	}

	public void HideOverlay()
	{
		_backdrop.Visible = false;
	}

	private static Label MakeLabel(string text, int fontSize, Color color)
	{
		var lbl = new Label
		{
			Text = text,
			MouseFilter = Control.MouseFilterEnum.Ignore
		};
		lbl.AddThemeFontSizeOverride("font_size", fontSize);
		lbl.AddThemeColorOverride("font_color", color);
		return lbl;
	}

	private static ColorRect MakeDivider() => new()
	{
		Color = new Color(0.36f, 0.50f, 0.68f, 0.35f),
		CustomMinimumSize = new Vector2(0f, 1f),
		MouseFilter = Control.MouseFilterEnum.Ignore
	};

	private static StyleBoxFlat MakeCardStyle(Color borderColor) => new()
	{
		BgColor = new Color(0.05f, 0.08f, 0.14f, 0.90f),
		BorderColor = borderColor,
		BorderWidthLeft = 2, BorderWidthRight = 2, BorderWidthTop = 2, BorderWidthBottom = 2,
		CornerRadiusTopLeft = 14, CornerRadiusTopRight = 14, CornerRadiusBottomLeft = 14, CornerRadiusBottomRight = 14,
		ContentMarginLeft = 28, ContentMarginRight = 28, ContentMarginTop = 18, ContentMarginBottom = 18
	};

	private static StyleBoxFlat MakeBarStyle(Color color) => new()
	{
		BgColor = color,
		CornerRadiusTopLeft = 4, CornerRadiusTopRight = 4, CornerRadiusBottomLeft = 4, CornerRadiusBottomRight = 4
	};
}
