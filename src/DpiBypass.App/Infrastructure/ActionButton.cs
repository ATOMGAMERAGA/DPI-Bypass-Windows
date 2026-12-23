using System.Windows;

namespace DpiBypass.App.Infrastructure;

/// <summary>An optional Fluent icon on a button, separate from its label and command.</summary>
/// <remarks>
/// A symbol name rather than a <see cref="System.Windows.Media.Geometry"/>, because the
/// geometry a button needs depends on the size it draws at, and only
/// <see cref="FluentIcon"/> knows which of Fluent's per-size drawings that is. Handing
/// the template a path would freeze that decision at the call site.
/// </remarks>
public static class ActionButton
{
    public static readonly DependencyProperty SymbolProperty = DependencyProperty.RegisterAttached(
        "Symbol", typeof(string), typeof(ActionButton), new FrameworkPropertyMetadata(null));

    public static string? GetSymbol(DependencyObject element) => (string?)element.GetValue(SymbolProperty);

    public static void SetSymbol(DependencyObject element, string? value) => element.SetValue(SymbolProperty, value);

    /// <summary>The second, quieter line of a row: what the row or the setting does.</summary>
    /// <remarks>
    /// Belongs to the control rather than to a TextBlock under it, so the whole row is one
    /// target and a screen reader reads the explanation with the name it explains.
    /// </remarks>
    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.RegisterAttached(
        "Description", typeof(string), typeof(ActionButton), new FrameworkPropertyMetadata(string.Empty));

    public static string GetDescription(DependencyObject element) => (string)element.GetValue(DescriptionProperty);

    public static void SetDescription(DependencyObject element, string value) => element.SetValue(DescriptionProperty, value);

    /// <summary>The word at the end of a row that says what pressing it does.</summary>
    public static readonly DependencyProperty VerbProperty = DependencyProperty.RegisterAttached(
        "Verb", typeof(string), typeof(ActionButton), new FrameworkPropertyMetadata(string.Empty));

    public static string GetVerb(DependencyObject element) => (string)element.GetValue(VerbProperty);

    public static void SetVerb(DependencyObject element, string value) => element.SetValue(VerbProperty, value);
}
