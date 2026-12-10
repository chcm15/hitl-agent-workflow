using System.Text.Json.Nodes;
using HitlWorkflow.Agents;
using HitlWorkflow.Engine;
using HitlWorkflow.Events;

namespace HitlWorkflow.Tests;

/// <summary>Temporary folder with its own SQLite file and drafts folder, deleted after each test.</summary>
public sealed class Sandbox : IDisposable
{
    public Sandbox()
    {
        Root = Path.Combine(Path.GetTempPath(), "hitl-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "hitl.db");
    public string DraftsDirectory => Path.Combine(Root, "rascunhos");

    public static string ExampleWorkflowPath => Path.Combine(AppContext.BaseDirectory, "exemplos", "comunicado-associados.workflow.json");
    public static string KnowledgeBasePath => Path.Combine(AppContext.BaseDirectory, "exemplos", "base-clube.json");
    public static string ExampleWorkflowJson => File.ReadAllText(ExampleWorkflowPath);

    public static readonly Dictionary<string, string> December = new() { ["tema"] = "encontro-de-dezembro" };

    /// <summary>A fresh engine over the same files, as a new process would build it.</summary>
    public WorkflowEngine NewEngine(AgentRegistry registry) => new(new SqliteEventStore(DatabasePath), registry);

    public CountingRegistry DefaultAgents() => new(AgentRegistry.CreateDefault(KnowledgeBasePath, DraftsDirectory));

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a locked temp file must not fail the test.
        }
    }
}

/// <summary>Wraps the default agents and counts how many times each one runs.</summary>
public sealed class CountingRegistry
{
    private readonly Dictionary<string, int> _calls = [];

    public CountingRegistry(AgentRegistry inner)
    {
        Registry = new AgentRegistry();
        foreach (var name in inner.Names)
        {
            var agent = inner.Get(name);
            Registry.Add(name, new DelegateAgent((ctx, ct) =>
            {
                lock (_calls)
                {
                    _calls[name] = Calls(name) + 1;
                }

                return agent.RunAsync(ctx, ct);
            }));
        }
    }

    public AgentRegistry Registry { get; }

    public int Calls(string agent) => _calls.GetValueOrDefault(agent);
}

public sealed class DelegateAgent(Func<AgentContext, CancellationToken, Task<JsonObject>> run) : IAgent
{
    public Task<JsonObject> RunAsync(AgentContext context, CancellationToken ct) => run(context, ct);
}
