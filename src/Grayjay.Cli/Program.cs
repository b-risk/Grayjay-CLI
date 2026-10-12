using System.Text;
using Grayjay.Cli.Client;
using Grayjay.Cli.Host;

namespace Grayjay.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Upstream Grayjay logs to the console directly (verbosely in DEBUG builds). A CLI
        // must keep stdout machine-readable, so from here on stderr carries all logging and
        // results go through the saved stdout writer.
        var stdout = Console.Out;
        Console.SetOut(Console.Error);

        try
        {
            return await CliApp.RunAsync(args, stdout, Console.Error);
        }
        catch (GrayjayApiException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 3;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            if (Environment.GetEnvironmentVariable("GRAYJAY_CLI_DEBUG") == "1")
                Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
