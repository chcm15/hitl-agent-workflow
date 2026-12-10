using System.Text.Json.Nodes;
using HitlWorkflow.Agents;
using HitlWorkflow.Definition;
using HitlWorkflow.Engine;
using HitlWorkflow.Events;

namespace HitlWorkflow.Cli;

/// <summary>Command line front end. Every command opens the store, does one thing and exits.</summary>
public sealed class CliApp(TextWriter stdout, TextWriter stderr)
{
    public const int Ok = 0;
    public const int RunStopped = 1;
    public const int UsageError = 2;

    private const string Usage = """
        Uso: hitl <comando> [argumentos] [opções]

        Comandos:
          validate <workflow.json>                     valida o arquivo de workflow
          start <workflow.json> --param nome=valor     inicia uma execução e roda até o primeiro checkpoint
          status [execução]                            lista as execuções ou mostra uma
          approve <execução> [--comment texto]         aprova o checkpoint e segue
          adjust <execução> --comment texto            refaz a etapa pendente com o comentário
          reject <execução> --reason texto             rejeita e encerra a execução
          resume <execução>                            continua uma execução interrompida

        Opções:
          --db <arquivo>       banco SQLite (padrão: out/hitl.db)
          --kb <arquivo>       base local de fatos (padrão: exemplos/base-clube.json)
          --drafts <pasta>     pasta dos rascunhos (padrão: out/rascunhos)
          --run-id <id>        id da execução no start (padrão: gerado)
          --llm                usa LLM real nas etapas com prompt (lê LLM_BASE_URL, LLM_API_KEY, LLM_MODEL do .env)
        """;

    public async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        Arguments parsed;
        try
        {
            parsed = Arguments.Parse(args);
        }
        catch (ArgumentException ex)
        {
            await stderr.WriteLineAsync(ex.Message);
            await stderr.WriteLineAsync(Usage);
            return UsageError;
        }

        if (parsed.Command is null or "help" or "--help")
        {
            await stdout.WriteLineAsync(Usage);
            return parsed.Command is null ? UsageError : Ok;
        }

        try
        {
            return await ExecuteAsync(parsed, ct);
        }
        catch (WorkflowValidationException ex)
        {
            await stderr.WriteLineAsync(ex.Message);
            return UsageError;
        }
        catch (Exception ex) when (ex is InvalidDecisionException or InvalidOperationException or ConcurrencyException or ArgumentException or FileNotFoundException)
        {
            await stderr.WriteLineAsync($"Erro: {ex.Message}");
            return UsageError;
        }
    }

    private async Task<int> ExecuteAsync(Arguments a, CancellationToken ct)
    {
        using var http = a.Flags.Contains("--llm") ? new HttpClient() : null;
        var llm = http is null ? null : new LlmAgent(http, LlmOptions.From(DotEnv.Lookup(".env")));
        var registry = AgentRegistry.CreateDefault(a.Option("--kb", "exemplos/base-clube.json"), a.Option("--drafts", "out/rascunhos"), llm);

        if (a.Command == "validate")
        {
            var definition = WorkflowLoader.LoadFile(a.Positional(0, "arquivo de workflow"), registry.Names);
            await stdout.WriteLineAsync($"Workflow '{definition.Id}' válido: {definition.Steps.Count} etapas, " +
                $"{definition.Steps.Count(s => s.RequiresApproval)} com aprovação humana.");
            return Ok;
        }

        var engine = new WorkflowEngine(new SqliteEventStore(a.Option("--db", "out/hitl.db")), registry);
        RunState state;
        switch (a.Command)
        {
            case "start":
                var json = await File.ReadAllTextAsync(a.Positional(0, "arquivo de workflow"), ct);
                state = await engine.StartAsync(json, a.Params, a.OptionOrNull("--run-id"), ct);
                break;
            case "status" when a.PositionalCount == 0:
                return await ListRunsAsync(engine, ct);
            case "status":
                state = await engine.GetStatusAsync(a.Positional(0, "execução"), ct);
                break;
            case "approve":
                state = await engine.ApproveAsync(a.Positional(0, "execução"), a.OptionOrNull("--comment"), ct);
                break;
            case "adjust":
                state = await engine.AdjustAsync(a.Positional(0, "execução"), a.OptionOrNull("--comment") ?? "", ct);
                break;
            case "reject":
                state = await engine.RejectAsync(a.Positional(0, "execução"), a.OptionOrNull("--reason") ?? "", ct);
                break;
            case "resume":
                state = await engine.ResumeAsync(a.Positional(0, "execução"), ct);
                break;
            default:
                await stderr.WriteLineAsync($"Comando desconhecido '{a.Command}'.");
                await stderr.WriteLineAsync(Usage);
                return UsageError;
        }

        await PrintAsync(state, engine);
        return state.Status is RunStatus.Failed or RunStatus.Rejected ? RunStopped : Ok;
    }

    private async Task<int> ListRunsAsync(WorkflowEngine engine, CancellationToken ct)
    {
        var ids = await engine.ListRunIdsAsync(ct);
        if (ids.Count == 0)
        {
            await stdout.WriteLineAsync("Nenhuma execução registrada.");
        }

        foreach (var id in ids)
        {
            var state = await engine.GetStatusAsync(id, ct);
            var pending = state.PendingStepId is null ? "" : $" (etapa '{state.PendingStepId}')";
            await stdout.WriteLineAsync($"{id}  {state.WorkflowId}  {state.Status.ToLabel()}{pending}");
        }

        return Ok;
    }

    private async Task PrintAsync(RunState state, WorkflowEngine engine)
    {
        await stdout.WriteLineAsync($"Execução {state.RunId} ({state.WorkflowId}): {state.Status.ToLabel()}");
        foreach (var stepId in engine.StepOrder(state))
        {
            var step = state.Step(stepId);
            var attempts = step.Attempts > 1 ? $", {step.Attempts} execuções" : "";
            await stdout.WriteLineAsync($"  - {stepId}: {step.Status.ToLabel()}{attempts}");
        }

        if (state.Error is not null)
        {
            await stdout.WriteLineAsync($"Motivo: {state.Error}");
        }

        if (state.PendingStepId is { } pending)
        {
            await stdout.WriteLineAsync();
            await stdout.WriteLineAsync($"Saída da etapa '{pending}' para revisão:");
            foreach (var (name, value) in state.Step(pending).Output ?? [])
            {
                var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString(PrettyJson.Options);
                await stdout.WriteLineAsync($"[{name}]");
                await stdout.WriteLineAsync(text);
            }
            await stdout.WriteLineAsync();
            await stdout.WriteLineAsync($"Decida com: approve {state.RunId} | adjust {state.RunId} --comment \"...\" | reject {state.RunId} --reason \"...\"");
        }
    }
}
