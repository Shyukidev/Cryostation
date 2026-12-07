using Avalonia;
using Launcher.App.Artwork;

namespace Launcher.App.Library;

public static class SupportedGameCatalog
{
    private static readonly IReadOnlyList<LibraryGame> Games = Array.AsReadOnly(
    [
        new LibraryGame("inscryption", "Inscryption", "Daniel Mullins Games", 2021,
            new ArtworkDescriptor("Artwork.Inscryption", new ArtworkFocus(
                Cover: new Point(0.6, 0.55), Hero: new Point(0.55, 0.5),
                Banner: new Point(0.6, 0.55), Icon: new Point(0.69, 0.52))),
            GameInstallationState.NotDetected,
            allowsExecutableSelection: true),
        new LibraryGame("skul", "Skul: The Hero Slayer", "SouthPAW Games", 2021,
            new ArtworkDescriptor("Artwork.Skul", new ArtworkFocus(
                Cover: new Point(0.66, 0.42), Hero: new Point(0.6, 0.4),
                Banner: new Point(0.62, 0.45), Icon: new Point(0.68, 0.36))),
            GameInstallationState.NotDetected,
            allowsExecutableSelection: true),
        new LibraryGame("shadow-tower-abyss", "Shadow Tower Abyss", "FromSoftware", 2003,
            new ArtworkDescriptor("Artwork.ShadowTowerAbyss", new ArtworkFocus(
                Cover: new Point(0.51, 0.54), Hero: new Point(0.5, 0.5),
                Banner: new Point(0.51, 0.54), Icon: new Point(0.51, 0.55))),
            GameInstallationState.NotDetected)
    ]);

    public static IReadOnlyList<LibraryGame> GetGames() => Games;
}
