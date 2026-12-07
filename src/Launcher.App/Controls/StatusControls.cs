using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Launcher.App.ViewModels;

namespace Launcher.App.Controls;

internal static class TonePseudoClasses
{
    public static void Apply(IPseudoClasses classes, StatusTone tone)
    {
        classes.Set(":neutral", tone == StatusTone.Neutral);
        classes.Set(":info", tone == StatusTone.Info);
        classes.Set(":success", tone == StatusTone.Success);
        classes.Set(":warning", tone == StatusTone.Warning);
        classes.Set(":danger", tone == StatusTone.Danger);
        classes.Set(":accent", tone == StatusTone.Accent);
    }
}

/// <summary>A colored status dot with a short label. Add the <c>pill</c> class for a filled pill.</summary>
public sealed class StatusBadge : TemplatedControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<StatusBadge, string?>(nameof(Text));

    public static readonly StyledProperty<StatusTone> ToneProperty =
        AvaloniaProperty.Register<StatusBadge, StatusTone>(nameof(Tone));

    public StatusBadge()
    {
        TonePseudoClasses.Apply(PseudoClasses, Tone);
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public StatusTone Tone
    {
        get => GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ToneProperty)
        {
            TonePseudoClasses.Apply(PseudoClasses, Tone);
        }
    }
}

/// <summary>An inline message bar for information, success, warnings and errors.</summary>
public sealed class InfoBar : TemplatedControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<InfoBar, string?>(nameof(Title));

    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<InfoBar, string?>(nameof(Message));

    public static readonly StyledProperty<StatusTone> SeverityProperty =
        AvaloniaProperty.Register<InfoBar, StatusTone>(nameof(Severity), StatusTone.Info);

    /// <summary>
    /// Optional list under the message (q92): one row per item, the bullet in its own element, so
    /// an item's text can neither end its row nor imitate the bullet of another. Null hides it.
    /// </summary>
    public static readonly StyledProperty<IReadOnlyList<string>?> ItemsProperty =
        AvaloniaProperty.Register<InfoBar, IReadOnlyList<string>?>(nameof(Items));

    public InfoBar()
    {
        TonePseudoClasses.Apply(PseudoClasses, Severity);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public StatusTone Severity
    {
        get => GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    public IReadOnlyList<string>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SeverityProperty)
        {
            TonePseudoClasses.Apply(PseudoClasses, Severity);
        }
    }
}

/// <summary>
/// Explains why a list or screen is empty. Optional <see cref="ContentControl.Content"/> holds an action.
/// </summary>
public sealed class EmptyState : ContentControl
{
    public static readonly StyledProperty<Geometry?> IconProperty =
        AvaloniaProperty.Register<EmptyState, Geometry?>(nameof(Icon));

    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<EmptyState, string?>(nameof(Title));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<EmptyState, string?>(nameof(Description));

    public Geometry? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }
}
