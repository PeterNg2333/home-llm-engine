using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

var model = args[Array.IndexOf(args, "-m") + 1];
var port = int.Parse(args[Array.IndexOf(args, "--port") + 1]);
var failures = model + ".fail";
if (File.Exists(failures) && int.Parse(File.ReadAllText(failures)) is var left and > 0)
{
    File.WriteAllText(failures, (left - 1).ToString());
    return 1;
}

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port));
var app = builder.Build();
app.MapGet("/health", () => Results.Json(new { status = "ok" }));
app.MapPost("/v1/chat/completions", () => Results.Json(new { choices = new[] { new { message = new { content = "hi" }, finish_reason = "stop" } } }));
app.MapPost("/slots/{id}", async (HttpContext context) =>
{
    var directory = args[Array.IndexOf(args, "--slot-save-path") + 1];
    var body = await JsonNode.ParseAsync(context.Request.Body);
    var file = Path.Combine(directory, body!["filename"]!.GetValue<string>());
    if (context.Request.Query["action"] == "save") await File.WriteAllTextAsync(file, "kv");
    return File.Exists(file) ? Results.Json(new { }) : Results.NotFound();
});
app.MapPost("/crash", () =>
{
    _ = Task.Run(async () =>
    {
        await Task.Delay(100);
        System.Diagnostics.Process.GetCurrentProcess().Kill();
    });
    return Results.Ok();
});
await app.RunAsync();
return 0;
