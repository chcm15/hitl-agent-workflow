using System.Text.Json.Nodes;
using HitlWorkflow.Definition;

namespace HitlWorkflow.Agents;

/// <summary>What an agent receives for one step.</summary>
/// <param name="Comments">Human comments from earlier "adjust" decisions on this step, oldest first.</param>
public sealed record AgentContext(
    string RunId,
    StepDefinition Step,
    JsonObject Input,
    IReadOnlyList<string> Comments);

public interface IAgent
{
    Task<JsonObject> RunAsync(AgentContext context, CancellationToken ct);
}

/// <summary>
/// Maps agent names used in workflow files to implementations. When an LLM agent is set,
/// steps that declare a prompt use it; the other steps keep their local agent.
/// </summary>
public sealed class AgentRegistry
{
    private readonly Dictionary<string, IAgent> _agents = [];

    public IAgent? LlmAgent { get; init; }

    public IReadOnlySet<string> Names => _agents.Keys.ToHashSet();

    public AgentRegistry Add(string name, IAgent agent)
    {
        _agents[name] = agent;
        return this;
    }

    public IAgent Resolve(StepDefinition step)
    {
        if (LlmAgent is not null && step.Prompt is not null)
        {
            return LlmAgent;
        }

        return Get(step.Agent);
    }

    public IAgent Get(string name) =>
        _agents.TryGetValue(name, out var agent)
            ? agent
            : throw new InvalidOperationException($"Agente '{name}' não está registrado.");

    /// <summary>The deterministic agents used by default: no network, same input gives same output.</summary>
    public static AgentRegistry CreateDefault(string knowledgeBasePath, string draftsDirectory, IAgent? llmAgent = null) =>
        new AgentRegistry { LlmAgent = llmAgent }
            .Add("pesquisador", new ResearchAgent(knowledgeBasePath))
            .Add("redator", new WriterAgent())
            .Add("revisor-tom", new ToneReviewAgent())
            .Add("publicador", new DraftPublisherAgent(draftsDirectory));
}
