using AwAUI.UI;
using AvaStudio.Helpers;
using AvaStudio.Services.Playback;
using Slider = AwAUI.Controls.Slider;
using L = AwAUI.Icons.Lucide.LucideIcons;
using static AvaStudio.Views.Ui;

namespace AvaStudio.Views;

/// <summary>进度、时钟和音量各自响应，时间更新不会触发资料库和播放条的重建。</summary>
internal abstract partial class PlaybackControl : Component
{
    public PlaybackCoordinator Player { get; set; } = null!;

    protected override void OnMount() => Player.StateChanged += Update;
    protected override void OnUnmount() => Player.StateChanged -= Update;

    protected double Duration => Math.Max(0, (Player.Snapshot.Duration ?? Player.CurrentItem?.Duration ?? TimeSpan.Zero).TotalSeconds);
    protected abstract void Update(object? sender, EventArgs e);
}

internal sealed partial class SeekBar : PlaybackControl
{
    public Action<TimeSpan> Seek { get; set; } = null!;
    private bool _dragging;
    private double? _target;
    private long _previousTick = -1;

    protected override void Update(object? sender, EventArgs e)
    {
        var tick = (long)(Player.Snapshot.Position.TotalSeconds * 10);
        if (!_dragging && tick != _previousTick)
        {
            _previousTick = tick;
            Invalidate();
        }
    }

    protected override Node Build()
    {
        var duration = Duration;
        var slider = new Slider
        {
            AriaLabel = "播放进度",
            Class = "timeline",
            Minimum = 0,
            Maximum = Math.Max(0.1, duration),
            IsEnabled = duration > 0,
            Value = Math.Clamp(_target ?? Player.Snapshot.Position.TotalSeconds, 0, duration),
            SmallChange = 0.1,
            FormatValueText = value => DurationFormatter.FormatLong(TimeSpan.FromSeconds(value)),
            ValueChanged = value =>
            {
                if (_dragging)
                {
                    _target = value;
                    Invalidate();
                }
                else
                {
                    Seek(TimeSpan.FromSeconds(value));
                }
            },
        };
        var wrapper = Box("seek-wrapper", slider);
        wrapper.OnPointerDownCapture = _ => _dragging = true;
        wrapper.OnPointerCancel = _ => Finish(false);
        wrapper.OnPointerUpCapture = _ => Finish(true);
        return wrapper;
    }

    private void Finish(bool commit)
    {
        if (commit && _target is { } value)
        {
            Seek(TimeSpan.FromSeconds(value));
        }

        _target = null;
        _dragging = false;
        Invalidate();
    }
}

internal sealed partial class PlaybackTime : PlaybackControl
{
    public bool Short { get; set; }
    private (int Position, int Duration) _previous = (-1, -1);

    protected override void Update(object? sender, EventArgs e)
    {
        var time = ((int)Player.Snapshot.Position.TotalSeconds, (int)Duration);
        if (time != _previous)
        {
            _previous = time;
            Invalidate();
        }
    }

    protected override Node Build()
    {
        var time = DurationFormatter.FormatLong(Player.Snapshot.Position);
        return Label(Short ? time : $"{time} / {DurationFormatter.Format(TimeSpan.FromSeconds(Duration))}", "clock");
    }
}

internal sealed partial class VolumeControl : PlaybackControl
{
    public bool Narrow { get; set; }
    public Action<double> SetVolume { get; set; } = null!;
    public Action Toggle { get; set; } = null!;
    private (double Volume, bool Muted) _previous = (-1, false);

    protected override void Update(object? sender, EventArgs e)
    {
        var value = (Player.Volume, Player.IsMuted);
        if (_previous != value)
        {
            _previous = value;
            Invalidate();
        }
    }

    protected override Node Build() =>
        Box("volume", Tool(Player.IsMuted || Player.Volume == 0 ? L.VolumeX : L.Volume2,
            Player.IsMuted ? "取消静音 (M)" : "静音 (M)", Toggle),
            Narrow ? null : new Slider
            {
                AriaLabel = "音量",
                Class = "volume-level",
                Value = Player.IsMuted ? 0 : Player.Volume,
                ValueChanged = SetVolume,
            });
}
