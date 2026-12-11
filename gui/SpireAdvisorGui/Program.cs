namespace SpireAdvisorGui;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        int port = 47821;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--port" && int.TryParse(args[i + 1], out int parsed) && parsed is > 0 and <= 65535)
            {
                port = parsed;
            }
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(port));
    }
}
