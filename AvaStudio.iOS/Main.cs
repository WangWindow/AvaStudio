using AwAUI.iOS;
using AvaStudio.Services.Settings;

namespace AvaStudio.iOS;

public static class Program
{
    public static void Main(string[] args) =>
        IosAppBuilder.Create().RunApplication(_ => new App(new AppSettingsService(), []), args);
}
