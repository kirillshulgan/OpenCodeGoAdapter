using OpenCodeGoAdapter.Hosting;
using OpenCodeGoAdapter.Proxy;
using System.Text;

Console.OutputEncoding = Encoding.UTF8;

var builder = WebApplication.CreateBuilder(args);
builder.AddAdapter();

await using var app = builder.Build();
if (!await app.InitializeAdapterAsync())
    return;

app.UseMiddleware<AuthenticationMiddleware>();
app.MapProxyEndpoints();
await app.StartAsync();
await app.WaitForShutdownAsync();
