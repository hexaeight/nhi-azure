# HexaEight NHI on Azure Functions

Give your code its own HexaEight identity (an NHI) and run it in **your** Azure subscription.
You write the handler: what your NHI answers. This template does the rest:

- The NHI's signing key lives in your own Key Vault, which only the app's network can reach.
- Every key request is signed with that key.

## Before you start (once per machine)

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- [Azure Developer CLI (azd)](https://learn.microsoft.com/azure/developer/azure-developer-cli/install-azd)
- **Owner** on the Azure subscription you deploy to. The deployment gives the app's identity its permissions.

## 1. Get the code

```
azd init -t hexaeight/nhi-azure
```

`git clone` works too.

## 2. Write your handler

- Copy `src/Handlers/ExampleHandler.cs`, rename the class, and write your code. You can also replace the example.
- Use any number of files and any size.
- Every class that implements `IHeiaMemory` (answers questions) or `INhiOps` (operations, see below) is served automatically. You don't edit any other file.
- Need a package? Run `dotnet add package <name>` in `src/`.
- **Settings:** put them in `infra/app-settings.json`, for example `{ "MY_TABLE_URI": "https://..." }`. Read them with `Environment.GetEnvironmentVariable`. Names starting `NHI_` are reserved.
- Check that it compiles:

```
dotnet build src
```

### Operations (`INhiOps`)

A handler that does something on the NHI's own data, such as storing a record, implements `INhiOps`:

```csharp
public sealed class Notes : INhiOps
{
    public string Name => "notes";
    public string Description => "Keeps short notes for the person who calls. It does not search or share them.";
    public IReadOnlyList<NhiOp> Ops =>
    [
        new NhiOp("note.save", "write", "Save a note.", new JsonObject { ["text"] = "string" }, Idempotent: false),
        new NhiOp("note.list", "read",  "Your notes.",  new JsonObject(), Idempotent: true),
    ];
    public Task<JsonObject> CallAsync(NhiCall call, CancellationToken ct) => ...;
}
```

- Callers send `{ "op": "call", "name": "note.save", "args": { ... }, "idempotency_key": "..." }`. They see your operations with `describe`.
- Operation names are unique within an NHI.
- `kind` is `read` or `write`.
- A `write` that is not idempotent gets the caller's `idempotency_key`. Apply the same key only once.
- Return `{ "status": "applied", ... }` when the change is done, or `{ "status": "accepted", ... }` when it will be done later. A `read` returns `{ "status": "ok", ... }`.
- The caller gets `{ "op": "call", "status": "applied", "name": "note.save", "result": { ... } }`. `result` is everything you returned except `status`.
- `call.CallerId` and `call.CallerEmail` are proven by the platform. Check every value in `call.Args`.
- Refuse with `throw new HeiaRefusal("why")`.

## 3. Sign in to Azure

```
azd auth login
```

## 4. Deploy

```
azd up
```

1. It asks for:
   - a name for this deployment;
   - your subscription and region;
   - your email (the NHI's owner);
   - who can use the NHI (what it costs follows what your service serves):
     - **owner**: **nhi-self-agent**, just you. One user, you, and only your own data (2 NHI Credits per 30 days).
     - **users**: **nhi-user-agent**, anyone who signs in. Unlimited users, each to their own data: HexaEight proves who signed in, and your handler hands each person their own data (72 per 30 days).
     - **public**: **nhi-agent**, the agents and people you choose. The same service for every caller you allow, operation by operation, with no split by user (125 per 30 days). See [Who may call an nhi-agent](#who-may-call-an-nhi-agent).
2. It builds `src/` on your machine.
3. It creates the resource group `rg-<name>` with storage, a network, the Key Vault and its two keys, and the Function App.
4. It deploys your code.

At the end it prints:

```
NHI address:  https://fn-xxxx.azurewebsites.net/nhi
Next: open https://www.hexaeight.com/nhi/setup/setup.html and paste the NHI address.
```

Keep the NHI address: it is how you and the people you allow reach the NHI.

## 5. Give the NHI its identity

1. Open **https://www.hexaeight.com/nhi/setup/setup.html**.
2. Choose **Azure Function App** and paste your NHI address.
3. Choose a name:
   - **Generated:** a name like `nhi-quiet-river-...`.
   - **Your own domain:** `nhi-<label>.<your domain>`. The page shows a TXT record. Add it to your DNS, then click **Continue**.
4. Choose who can use it: the same choice you gave `azd up`, with the same owner email.
5. Approve with your phone (HexaEight Authenticator).

NHI Credits are charged only when the identity is issued. Help: https://www.hexaeight.com/nhi/setup/help.html

## Who may call an nhi-agent

Only you, the NHI's owner, set the rules. You can use your email or your own browser identity. The rules are sealed with the NHI's own key, so nobody with access to the storage account or the vault can read or change them. Until you set rules, only you can call it.

One rule per line:

```
p, <caller>, <nhi name or *>, <operation or *>, default, inbound, allow|deny
```

```
p, agent.example.com, *, *,         default, inbound, allow
p, *@example.com,     *, search,    default, inbound, allow
p, *,                 *, note.save, default, inbound, allow
```

- **caller** is an agent's name, an email, or a pattern such as `*@example.com`.
- **operation** is `search`, one of your operations, a pattern such as `note.*`, or `*` for all.
- A `deny` wins over an `allow`.

## Your handler reads Azure data?

Give the NHI's identity access to that data, and nothing more. For example, for a storage table:

```
az role assignment create --assignee-object-id $(azd env get-value NHI_PRINCIPAL_ID) \
  --assignee-principal-type ServicePrincipal --role "Storage Table Data Reader" \
  --scope <the table's resource ID>
```

In your code, use `new DefaultAzureCredential()`.

## Later

- **Changed your handler?** Run `azd deploy`. Only the code is replaced. The keys, the store and the identity stay.
- **Changed `infra/` or `app-settings.json`?** Run `azd provision`.
- **Remove everything:** run `azd down --purge`. The NHI's keys are deleted with it, so the NHI stops working for good.

## Costs

When idle, nothing here bills on its own:

- no Application Insights;
- no always-ready instances;
- 512 MB instances, capped at 5.

You pay Azure for runs and storage, usually cents a month at low volume. The NHI itself costs NHI Credits.

## The NHI library

`src/lib/HexaEight.NhiHost.dll` is the NHI itself: one file, version 0.3.2. It contains no cloud code. Everything that touches your Azure resources is source in `src/Cloud/`, so you can read it.

The same file is attached to this repository's [releases](https://github.com/hexaeight/nhi-azure/releases) with its SHA-256. To check your copy:

```
sha256sum src/lib/HexaEight.NhiHost.dll                                # Linux, macOS
Get-FileHash src/lib/HexaEight.NhiHost.dll -Algorithm SHA256            # Windows
```
