namespace Launcher.App.ViewModels;

public sealed record NavigationPage(
    string Id,
    string Title,
    string Heading,
    string Description,
    string NextStep);
