using CSiBridge.Mcp;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class PluginRouting
{
    private static void CheckSelection()
    {
        void Expect(string mode, int? pid, int[] hosts, string expected)
        {
            var trace = new List<string>();
            var result = CsiBridgeCom.RouteConnection<string>(mode, pid,
                () =>
                {
                    trace.Add("discover");
                    return hosts.Select(id => new PluginInstanceInfo { Pid = id }).ToList();
                },
                host =>
                {
                    trace.Add($"probe-{host.Pid}");
                    return host.Pid == 1 ? null : $"plugin-{host.Pid}";
                },
                target => $"com-{target}", () => "start-com");
            trace.Add(result);
            if (string.Join(" ", trace) != expected)
                throw new Exception($"Expected {expected}, got {string.Join(" ", trace)}");
        }

        Expect("start", null, [2], "start-com");
        Expect("attach", null, [], "discover com-");
        Expect("attach", null, [1, 2, 3], "discover probe-1 probe-2 plugin-2");
        Expect("attach", null, [1], "discover probe-1 com-");
        Expect("attach", 3, [2, 3], "discover probe-3 plugin-3");
        Expect("attach", 1, [1, 2], "discover probe-1 com-1");
        Expect("attach", 4, [2, 3], "discover com-4");
        Console.WriteLine("Automatic transport selection, startup and PID fallback passed.");
    }

    public static async Task Run(string root)
    {
        CheckSelection();
        foreach (var product in ProductConfig.All)
        {
            var key = product.Key;
            int pid = Environment.ProcessId;
            var dir = Directory.CreateDirectory(Path.Combine(root, key + "-mcp-cs", "instances"));
            var file = Path.Combine(dir.FullName, $"{key}-{pid}.json");
            void Publish(string? label, string prefix, string token = "test") =>
                File.WriteAllText(file, JsonSerializer.Serialize(new
                    { product = label, pid, pipeName = $"{prefix}-mcp-{pid}", token }));
            void Expect(int count)
            {
                if (CsiBridgeCom.DiscoverPluginInstances(product, root).Count != count)
                    throw new Exception($"Unexpected {key} plugin discovery result");
            }

            Publish("unrelated", key);
            Expect(0);
            Publish(key, "other");
            Expect(0);
            Publish(key, key, "");
            Expect(0);
            Publish(null, key);
            Expect(product.IsBridge ? 1 : 0);
            Publish(key, key);
            Expect(1);
            File.WriteAllText(Path.Combine(dir.FullName, $"{key}-2147483647.json"),
                JsonSerializer.Serialize(new { product = key, pid = int.MaxValue,
                    pipeName = $"{key}-mcp-2147483647", token = "stale" }));
            Expect(1);

            var info = JsonNode.Parse(File.ReadAllText(file))!;
            info["expiresUtc"] = DateTimeOffset.UtcNow.AddMinutes(-1);
            File.WriteAllText(file, info.ToJsonString());
            Expect(0);
            Publish(key, key);
            var plugin = CsiBridgeCom.DiscoverPluginInstances(product, root).Single();
            plugin.PipeName = $"csix-test-{Guid.NewGuid():N}";
            if (Environment.Version.Major != 10) throw new Exception($"Expected .NET 10, got {Environment.Version}");
            using var host = Process.Start(new ProcessStartInfo("dotnet")
            {
                ArgumentList = { Path.Combine(AppContext.BaseDirectory, "OfflinePluginHost.dll"), key, plugin.PipeName },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            }) ?? throw new Exception("Cannot start offline plugin host");
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                if (await host.StandardOutput.ReadLineAsync(deadline.Token) != "ready")
                    throw new Exception("Offline plugin host failed to start");
                plugin.Pid = host.Id;
                using var com = new CsiBridgeCom(product);
                var path = product.IsEtabs ? "ETABSObject.SapModel.GetVersion" : "SapObject.SapModel.GetVersion";
                Task<InvokeResult> Send() => com.Sta.RunAsync(() => com.InvokeViaPluginPipe(plugin, path, null),
                    TimeSpan.FromSeconds(5));
                if ((string?)(await Send()).Outputs["Version"] != "offline") throw new Exception("Lost output");
                if (product.IsBridge)
                {
                    plugin.Product = null;
                    await Send();
                }
                try { await Send(); throw new Exception("Accepted wrong product response"); }
                catch (CsiError ex) when (ex.Message.Contains("does not match")) { }
                await host.WaitForExitAsync(deadline.Token);
                if (host.ExitCode != 0) throw new Exception($"Offline plugin host exited with {host.ExitCode}");
                Console.WriteLine($"{key} offline plugin checks passed (.NET 10 gateway to .NET 8 host).");
            }
            finally
            {
                if (!host.HasExited) host.Kill();
            }
        }
    }
}
