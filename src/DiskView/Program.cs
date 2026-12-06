using DiskView.Core.Cli;

namespace DiskView;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            var app = new DiskViewApp();
            return app.Run([]);
        }

        return CliRunner.Run(args, Console.Out, Console.Error);
    }
}
