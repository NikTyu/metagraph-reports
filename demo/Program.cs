namespace Metagraph.Demo;

internal static class DemoProgram
{
    public static async Task Main(string[] args)
    {
        var app = WebApplication.Create(args);
        TaskTrackerStorage.Map(app);
        await app.RunAsync();
    }
}
