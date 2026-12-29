using System.Threading.Tasks;
using AwAUI.Browser;
using AvaStudio.Services.Settings;

namespace AvaStudio.Browser;

public static class Program
{
    public static Task<int> Main(string[] args) =>
        BrowserAppBuilder.Create().RunApplicationAsync(new App(new AppSettingsService(), []), args);
}
