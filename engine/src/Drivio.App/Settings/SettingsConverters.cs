using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Drivio.App.Settings;

/// <summary>Visible when the bound text is not empty; collapsed otherwise.</summary>
internal sealed class TextVisibilityConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static TextVisibilityConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Collapsed when the bound value is true; visible otherwise (the converse of the shell's visibility converter).</summary>
internal sealed class InverseVisibilityConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static InverseVisibilityConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visible when the bound number is above zero.</summary>
internal sealed class CountVisibilityConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static CountVisibilityConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int count && count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>The negation of a Boolean (both ways).</summary>
internal sealed class NotConverter : IValueConverter
{
    /// <summary>The shared instance.</summary>
    public static NotConverter Instance { get; } = new();

    /// <inheritdoc />
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}
