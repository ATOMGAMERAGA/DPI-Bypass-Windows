using System.Windows;
using System.Windows.Media;

namespace DpiBypass.App.Infrastructure;

/// <summary>
/// Lets the window's material through the cards that lie on it.
/// </summary>
/// <remarks>
/// Cards cover most of this window, and while they were painted solid the material behind
/// them showed in the gaps only: Mica was on, and nobody could tell. Each surface keeps its
/// own colour and gives up part of its opacity, how much being the palette's to say. The
/// see-through brushes live on the window under the palette's own keys, so every style finds
/// them first and a flat window finds the palette again as soon as they are taken away.
/// Anything that lies over other content - the update question, menus - uses other keys and
/// stays solid.
/// </remarks>
internal static class MaterialSurfaces
{
    private static readonly string[] Keys =
    [
        "AppCardBackgroundBrush",
        "AppHeroBackgroundBrush",
        "AppSubtleBackgroundBrush",
        "AppCodeBackgroundBrush",
    ];

    /// <summary>Call again after the palette changed: the brushes are made from it.</summary>
    public static void Show(Window window)
    {
        if (Application.Current?.TryFindResource("AppMaterialSurfaceOpacity") is not double opacity)
        {
            return;
        }

        foreach (var key in Keys)
        {
            if (Application.Current.TryFindResource(key) is SolidColorBrush solid)
            {
                var colour = solid.Color;
                colour.A = (byte)Math.Round(255 * opacity);
                var brush = new SolidColorBrush(colour);
                brush.Freeze();
                window.Resources[key] = brush;
            }
        }
    }

    public static void Hide(Window window)
    {
        foreach (var key in Keys)
        {
            window.Resources.Remove(key);
        }
    }
}
