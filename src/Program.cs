// HexaEight NHI on Azure Functions (Flex Consumption).
//
// YOU DON'T NEED TO EDIT THIS FILE. Write your handlers in Handlers/: every class in this app that implements
// IHeiaMemory (answers questions) or INhiOps (operations on the NHI's own data) is served by the NHI automatically.
// Settings your handlers need go in infra/app-settings.json.
// For an nhi-agent (type "public"), who may call it is set by you, its owner, from Glyph after setup (sealed with the
// NHI's own key; nothing to edit here).
//
// What this file does: opens the NHI's store in YOUR storage account (src/Cloud/AzureBlobStore.cs), hands the NHI
// YOUR Key Vault keys (src/Cloud/KeyVault.cs), and serves the fixed routes in NhiRoutes.cs (setup, resourceinfo, and
// DDE requests answered by your handlers). The NHI itself is lib/HexaEight.NhiHost.dll.

using System.Reflection;
using HexaEight.NhiHost;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NhiApp.Cloud;

// The audit trail goes to the NHI's own store (audit/YYYY-MM-DD/HH.log): no logging service to install or pay for.
var store = Stores.FromEnvironment();
var audit = new AuditTrail(store);
void Audit(string line) => audit.Write(line);

// NHI_SIGN_KEY: the NHI signs every key request with your Key Vault key. NHI_WRAP_KEY: the store key is kept wrapped
// by your Key Vault. Both are set by the deployment (infra/resources.bicep).
INhiSigningKey? signingKey = KeyVaultSigningKey.FromEnvironment();
IStoreKeyWrapper? storeKeyWrapper = KeyVaultStoreKeyWrapper.FromEnvironment();
// NHI_SEED_VAULT (optional): keep the NHI's self-key seeds in your Key Vault; unset = in the NHI's store.
INhiSeedStore? seedStore = KeyVaultSeedStore.FromEnvironment();
var setup = await NhiSetup.FromEnvironmentAsync(store, Audit, signingKey, storeKeyWrapper, seedStore);

var builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();
builder.Services.AddSingleton(setup);

// Your handlers: every non-abstract class in this app that implements IHeiaMemory or INhiOps.
static List<Type> Implementing(Type iface) => Assembly.GetExecutingAssembly().GetTypes()
    .Where(t => t is { IsClass: true, IsAbstract: false } && iface.IsAssignableFrom(t))
    .OrderBy(t => t.FullName, StringComparer.Ordinal)
    .ToList();
var memories = Implementing(typeof(IHeiaMemory));
var operations = Implementing(typeof(INhiOps));
foreach (var t in memories) builder.Services.AddSingleton(typeof(IHeiaMemory), t);
foreach (var t in operations) builder.Services.AddSingleton(typeof(INhiOps), t);

// The IP block at Azure's front door (default on; see AzureIpBlocker.cs). Owner controls: nhi-admin/1.
builder.Services.AddSingleton(sp => new NhiService(setup, sp.GetServices<IHeiaMemory>(), sp.GetServices<INhiOps>(), Audit,
                                                   null, new NhiApp.AzureIpBlocker()));
var host = builder.Build();

try
{
    var svc = host.Services.GetRequiredService<NhiService>();
    Console.WriteLine($"NHI host: guard {svc.Guard.Describe()}");
    Console.WriteLine($"NHI host: signing key {(setup.SigningKey is null ? "none (unkeyed)" : setup.SigningKey.Describe)}");
    Console.WriteLine($"NHI host: store {setup.StoreDescription}, reach {setup.ExpectedReach}, " +
                      $"memories [{string.Join(",", svc.MemoryNames)}], operation handlers [{string.Join(",", operations.Select(t => t.Name))}], " +
                      $"setup fingerprint {setup.FingerprintAsync().GetAwaiter().GetResult()}");
    if (memories.Count + operations.Count == 0)
        Console.WriteLine("NHI host: no handlers found - add a class implementing IHeiaMemory or INhiOps in Handlers/");
}
catch (Exception e) { Console.WriteLine("NHI host: not ready (" + e.GetType().Name + ": " + e.Message + ")"); }

host.Run();
await audit.DisposeAsync();   // flush the last lines on shutdown
