using System.Text;
using HitlWorkflow.Cli;

Console.OutputEncoding = Encoding.UTF8;
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // Stop gracefully: the step in progress is not recorded and runs again on "resume".
    e.Cancel = true;
    cts.Cancel();
};

return await new CliApp(Console.Out, Console.Error).RunAsync(args, cts.Token);
