using Csix.Transport;
using System.IO.Pipes;
using System.Text.Json.Nodes;

// Exercise the plugin transport under the CSI runtime without installing CSI.
if (Environment.Version.Major != 8) throw new Exception($"Expected .NET 8, got {Environment.Version}");
var key = args[0];
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
using var pipe = new NamedPipeServerStream(args[1], PipeDirection.InOut, 1,
    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
Console.WriteLine("ready");
await pipe.WaitForConnectionAsync(deadline.Token);
var reader = new PipeFrames(pipe);
using var writer = new StreamWriter(pipe) { AutoFlush = true };
var session = new PipeSession(key, "test");

async Task Reply(string? label)
{
    var frame = await reader.ReadAsync(PipeFrames.RequestLimit, deadline.Token);
    var req = JsonNode.Parse(frame ?? throw new EndOfStreamException())!.AsObject();
    if (!session.Accept(req)) throw new Exception("Invalid plugin request");
    var result = InProcessInvoker.Invoke(new FakeModel(), typeof(FakeModel),
        (string)req["path"]!, req["args"]);
    result["requestId"] = req["requestId"]!.DeepClone();
    if (label != null) result["product"] = label;
    await writer.WriteLineAsync(result.ToJsonString());
}

await Reply(key);
if (key == "csibridge") await Reply(null); // Legacy bridge response
await Reply("unrelated");

internal sealed class FakeModel
{
    public int GetVersion(ref string Version)
    {
        Version = "offline";
        return 0;
    }
}
