using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using AvaStudio.Services.Settings;
using AvaStudio.Views;

namespace AvaStudio;

public sealed class App(AppSettingsService settings, string[] args) : Application
{
    public override void OnFrameworkInitializationCompleted()
    {
        var shell = new StudioShell(settings, args);
        if (Lifetime is DesktopApplicationLifetime desktop)
        {
            desktop.MainWindow = new Window(new WindowOptions
            {
                Title = "AvaStudio",
                Size = new Size(1160, 760),
                MinWidth = 480,
                MinHeight = 380,
                StartupLocation = WindowStartupLocation.CenterScreen,
                Decorations = WindowDecorations.ExtendClientArea,
                CornerPreference = WindowCornerPreference.Round,
                Backdrop = OperatingSystem.IsWindows() ? WindowBackdrop.Mica : WindowBackdrop.None,
                Icon = AppResources.Logo,
            })
            { Content = shell };
        }
        else if (Lifetime is SingleViewApplicationLifetime single)
        {
            single.MainView = shell;
        }
    }
}

internal static class AppResources
{
    internal static readonly Bitmap Logo = PngCodec.Decode(Read("Assets.Icon.png"));
    internal static readonly string Styles = System.Text.Encoding.UTF8.GetString(Read("Views.Studio.css"));

    private static byte[] Read(string path)
    {
        using var stream = typeof(App).Assembly.GetManifestResourceStream($"AvaStudio.{path}")
            ?? throw new InvalidOperationException($"找不到应用资源 {path}");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
