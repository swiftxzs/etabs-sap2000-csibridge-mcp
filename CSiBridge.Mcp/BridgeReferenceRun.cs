using System.Diagnostics;
using System.Text.Json;

namespace CSiBridge.Mcp;

internal static class BridgeReferenceRun
{
    internal static async Task<string> Run(string id, int seconds,Action<string>? onFailure=null, Action<CsiBridgeCom>? inspect=null)
    {
        if (seconds is < 1 or > 3600) throw new ArgumentException("Invalid native timeout");
        var job = BridgeJob.Get(id);
        if ((bool?)job["coverage_verified"] != true || (bool?)job["active"] != false || job["cleaned_utc"] != null)
            throw new Exception("Use an inactive verified job with retained files");
        using var reservation=BridgeJob.Reserve();
        string root = (string)job["directory"]!;
        var source = job["evidence"]!;
        var stamps = source["files"]!.Deserialize<BridgeEvidence.Stamp[]>()!;
        var identity = source["identity"]!.Deserialize<BridgeEvidence.Identity>()!;
        var types = source["types"]!.Deserialize<Dictionary<string,string>>()!;
        var cuts = source["cuts"]!.Deserialize<HashSet<BridgeBatches.Cut>>()!;
        string dir = Directory.CreateTempSubdirectory("csix-uninterrupted-").FullName;
        string model = Path.Combine(dir, "design.bdb");
        Console.Error.WriteLine($"Reference {id} {dir}");
        BridgeEvidence.Copy(Path.Combine(root, "source.BDB"), model, stamps);
        using var c = new CsiBridgeCom(ProductConfig.CSiBridge);
        var exe = Path.Combine(c.InstallDir,"CSiBridge.exe");
        var before = File.GetLastWriteTimeUtc(model);
        var watch = Stopwatch.StartNew();
        string state = "unverified";
        int? exitCode=null;
        string? failure=null;
        var members=source["members"]!.Deserialize<BridgeBatches.Member[]>()!;
        var combinations=members.Select(x=>x.Parent).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var leafCases=members.Select(x=>x.Child).Where(x=>!combinations.Contains(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        try
        {
            using var proc = BridgeBatches.StartNative(new(exe) { UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden, ArgumentList = { model, "/B", "P", "/C" } });
            while (!proc.WaitForExit(250))
            {
                if (!StaExecutor.Token.IsCancellationRequested && watch.Elapsed.TotalSeconds < seconds) continue;
                proc.Kill(true);
                if (!proc.WaitForExit(10000)) throw new IOException("Native termination uncertain");
                exitCode=proc.ExitCode;
                StaExecutor.Token.ThrowIfCancellationRequested();
                throw new TimeoutException("Uninterrupted reference timed out");
            }
            watch.Stop();
            exitCode=proc.ExitCode;
            if (proc.ExitCode != 0) throw new Exception($"Native exit {proc.ExitCode}");
            BridgeEvidence.CheckOutput(model, before, stamps);
            await c.Sta.RunAsync(() =>
            {
                try
                {
                    c.Connect("start", programPath:exe, visible:false);
                    c.Checked("File.OpenFile",new object[]{model});
                    if (!string.Equals(c.ModelFile(), model, StringComparison.OrdinalIgnoreCase)) throw new Exception("Wrong reference model");
                    BridgeEvidence.CheckIdentity(identity, BridgeEvidence.Read(c, identity.Bridge));
                    BridgeBatches.ValidateInputs(c, identity.Bridge, types.Keys.ToArray(),
                        source["demands"]!.Deserialize<BridgeBatches.Demand[]>()!,
                        source["members"]!.Deserialize<BridgeBatches.Member[]>()!, cuts, BridgeBatches.ReadScope(source));
                    BridgeBatches.Results(c, identity.Bridge, types, BridgeBatches.ReadScope(source), cuts, dir, new { source, reference = id });
                    inspect?.Invoke(c);
                    return true;
                }
                finally { StaExecutor.Cleanup(()=>{ if (c.IsConnected) c.Disconnect(true); }); }
            });
            state = "available";
            return dir;
        }
        catch(Exception e)
        {
            failure=e is TimeoutException ? "timeout" : e.Message;
            throw;
        }
        finally
        {
            BridgeJob.Atomic(Path.Combine(dir,"reference.json"),JsonSerializer.Serialize(new
            {
                schema_version = 1, job_id = id, state, elapsed_seconds = watch.Elapsed.TotalSeconds,
                timeout_seconds = seconds, identity, files = stamps,
                results_sha256 = state == "available" ? BridgeEvidence.Hash(Path.Combine(dir,"results.json")) : null, combinations = combinations.Count,
                combination_members=members.Length, referenced_cases=leafCases.Length, exit_code=exitCode, failure,
                invocation="CSiBridge.exe design.bdb /B P /C"
            }));
            if (state=="unverified") onFailure?.Invoke(dir);
            Console.Error.WriteLine($"{state} {watch.Elapsed.TotalSeconds:F1}s");
        }
    }
}
