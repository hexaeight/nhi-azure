using HexaEight.NhiHost;

namespace NhiApp.Handlers;

/// <summary>
/// EXAMPLE HANDLER. Copy this file, rename the class, and write your own (or replace this one).
///
/// Every class in this app that implements IHeiaMemory or INhiOps is served by the NHI automatically; there is no other
/// file to edit. This one is an IHeiaMemory: it only answers questions. It gets the question and the caller, which the
/// platform has proven (with "owner" reach that is always you; with "users" reach it is whoever is asking; for an
/// nhi-agent, whoever your rules let in). A handler that DOES something on the NHI's own data, such as storing a record,
/// implements INhiOps instead (see README).
///
///   Name         what callers ask for (letters, digits, '-')
///   Description  read by a model on every turn: what this answers, and what it does NOT answer
///   SearchAsync  the answer, as rows of text with their source
///
/// Settings: put them in infra/app-settings.json and read them with Environment.GetEnvironmentVariable("NAME").
/// Azure data: give the NHI's identity access (see README) and use new DefaultAzureCredential() in your code.
/// Refuse with: throw new HeiaRefusal("why").
/// </summary>
public sealed class ExampleHandler : IHeiaMemory
{
    public string Name => "hello";

    public string Description =>
        "A greeting from this NHI. It says who is asking (as the platform proved it) and repeats the question. " +
        "It holds no other data.";

    public long Docs => 1;

    public Task<IReadOnlyList<HeiaResult>> SearchAsync(HeiaQuery q, CancellationToken ct)
    {
        IReadOnlyList<HeiaResult> rows =
        [
            new HeiaResult(1.0, "hello", "example handler",
                $"Hello {q.CallerEmail}. You asked: \"{q.Query}\". This NHI ({q.Nhi}) runs the example handler."),
        ];
        return Task.FromResult(rows);
    }
}
