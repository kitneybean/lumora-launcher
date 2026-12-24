using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Lumora.Launcher.App.Controls;

/// <summary>Displays Lumora's generated space artwork with an optional, low-cost snowfall overlay.</summary>
public sealed class SpaceBackdrop : Control
{
    public static readonly StyledProperty<int> SeedProperty =
        AvaloniaProperty.Register<SpaceBackdrop, int>(nameof(Seed), 7);

    public static readonly StyledProperty<bool> IsAnimatedProperty =
        AvaloniaProperty.Register<SpaceBackdrop, bool>(nameof(IsAnimated), true);

    public static readonly StyledProperty<bool> SnowfallProperty =
        AvaloniaProperty.Register<SpaceBackdrop, bool>(nameof(Snowfall));

    public static readonly StyledProperty<bool> WinterProperty =
        AvaloniaProperty.Register<SpaceBackdrop, bool>(nameof(Winter));

    static SpaceBackdrop()
    {
        AffectsRender<SpaceBackdrop>(SeedProperty, SnowfallProperty, WinterProperty);
        ClipToBoundsProperty.OverrideDefaultValue<SpaceBackdrop>(true);
        IsHitTestVisibleProperty.OverrideDefaultValue<SpaceBackdrop>(false);
    }

    private static readonly Lazy<Bitmap> StandardBackground = new(() =>
        new Bitmap(AssetLoader.Open(new Uri("avares://Lumora/Assets/lumora-space.png"))));
    private static readonly Lazy<Bitmap> WinterBackground = new(() =>
        new Bitmap(AssetLoader.Open(new Uri("avares://Lumora/Assets/lumora-space-winter.png"))));
    private static readonly IBrush SnowBrush = new SolidColorBrush(Color.FromArgb(155, 216, 242, 255));

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly DateTime _start = DateTime.UtcNow;
    private Snowflake[] _snowflakes = [];
    private int _snowSeed = int.MinValue;
    private Size _snowSize;

    private readonly record struct Snowflake(double X, double Y, double Size, double Speed, double Drift, double Phase);

    public SpaceBackdrop()
    {
        _timer.Tick += (_, _) => InvalidateVisual();
    }

    public int Seed { get => GetValue(SeedProperty); set => SetValue(SeedProperty, value); }
    public bool IsAnimated { get => GetValue(IsAnimatedProperty); set => SetValue(IsAnimatedProperty, value); }
    public bool Snowfall { get => GetValue(SnowfallProperty); set => SetValue(SnowfallProperty, value); }
    public bool Winter { get => GetValue(WinterProperty); set => SetValue(WinterProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsAnimatedProperty || change.Property == IsVisibleProperty)
            UpdateTimer();
    }

    private void UpdateTimer()
    {
        if (IsAnimated && IsVisible && VisualRoot is not null)
            _timer.Start();
        else
            _timer.Stop();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bitmap = Winter ? WinterBackground.Value : StandardBackground.Value;
        var source = new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        var scale = Math.Max(Bounds.Width / source.Width, Bounds.Height / source.Height);
        if (scale <= 0)
            return;

        var width = source.Width * scale;
        var height = source.Height * scale;
        var destination = new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
        context.DrawImage(bitmap, source, destination);

        if (!Snowfall)
            return;
        EnsureSnowflakes();
        var time = IsAnimated ? (DateTime.UtcNow - _start).TotalSeconds : 0;
        foreach (var flake in _snowflakes)
        {
            var x = (flake.X + Math.Sin(time * 0.55 + flake.Phase) * flake.Drift + 1) % 1 * Bounds.Width;
            var y = (flake.Y + time * flake.Speed) % 1 * Bounds.Height;
            var size = flake.Size;
            context.DrawEllipse(SnowBrush, null, new Rect(x, y, size, size));
        }
    }

    private void EnsureSnowflakes()
    {
        if (_snowSeed == Seed && _snowSize == Bounds.Size)
            return;

        _snowSeed = Seed;
        _snowSize = Bounds.Size;
        var random = new Random(Seed + 7919);
        var count = Math.Clamp((int)(Bounds.Width * Bounds.Height / 18000), 18, 72);
        _snowflakes = new Snowflake[count];
        for (var index = 0; index < count; index++)
        {
            _snowflakes[index] = new Snowflake(
                random.NextDouble(), random.NextDouble(), 1.5 + random.NextDouble() * 2.5,
                0.018 + random.NextDouble() * 0.045, 0.008 + random.NextDouble() * 0.02,
                random.NextDouble() * Math.PI * 2);
        }
    }
}
