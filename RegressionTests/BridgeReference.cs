using CSiBridge.Mcp;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class BridgeReference
{
    internal static async Task Repartition(string reference,int size,bool reverse,string destination)
    {
        var manifest=JsonNode.Parse(File.ReadAllBytes(Path.Combine(reference,"reference.json")))!;
        string id=(string)manifest["job_id"]!;
        var original=BridgeJob.Get(id);
        var source=original["evidence"]!;
        var stamps=source["files"]!.Deserialize<BridgeEvidence.Stamp[]>()!;
        var identity=source["identity"]!.Deserialize<BridgeEvidence.Identity>()!;
        var demands=source["demands"]!.Deserialize<BridgeBatches.Demand[]>()!;
        if (size is not (1 or 2 or 4 or 8) || demands.GroupBy(d=>d.Request).Max(g=>g.Count())<=size)
            throw new ArgumentException("Use 1, 2, 4 or 8 and require a genuine split");
        BridgeComparison.ReferenceSource(manifest,source,reference);
        string model=Path.Combine(Directory.CreateTempSubdirectory("csix-repartition-").FullName,"test.bdb");
        BridgeEvidence.Copy(Path.Combine((string)original["directory"]!,"source.BDB"),model,stamps);
        using var c=new CsiBridgeCom(ProductConfig.CSiBridge);
        string jobId;
        try
        {
            await c.Sta.RunAsync(()=>
            {
                c.Connect("start",visible:false);
                c.Checked("File.OpenFile",new object[]{model});
                if (!string.Equals(c.ModelFile(),model,StringComparison.OrdinalIgnoreCase) || !c.IsModelLocked())
                    throw new InvalidDataException("Invalid copied model or missing saved analysis");
                BridgeEvidence.CheckIdentity(identity,BridgeEvidence.Read(c,identity.Bridge));
                BridgeEvidence.Verify(model,stamps);
                c.AnalyzedRevision=c.ModelRevision;
                c.SavedAnalysis=new(model,stamps);
                return true;
            });
            var result=(Dictionary<string,object?>)(await BridgeBatches.Run(c,identity.Bridge,300,size,reverse))!;
            jobId=(string)result["job_id"]!;
            Console.WriteLine($"Repartition {id} size {size} reverse {reverse} job {jobId}");
        }
        finally { await c.Sta.RunAsync(()=>{ if(c.IsConnected) c.Disconnect(true); return true; }); }
        BridgeComparison.Run(jobId,reference,destination);
    }

    internal static async Task<string> Small(string id, int size, bool reverse,string? failurePath=null)
    {
        var job = BridgeJob.Get(id);
        if ((bool?)job["coverage_verified"] != true || (bool?)job["active"] != false || job["cleaned_utc"] != null)
            throw new Exception("Use an inactive verified fixture");
        var source = job["evidence"]!;
        var stamps = source["files"]!.Deserialize<BridgeEvidence.Stamp[]>()!;
        var identity = source["identity"]!.Deserialize<BridgeEvidence.Identity>()!;
        var demands = source["demands"]!.Deserialize<BridgeBatches.Demand[]>()!;
        var members = source["members"]!.Deserialize<BridgeBatches.Member[]>()!;
        if (size is not (1 or 2 or 4 or 8)) throw new ArgumentException("Use size 1, 2, 4 or 8");
        var selected = demands.GroupBy(x => x.Request).SelectMany(group => group.Take(size+1)).ToArray();
        var parts = BridgeBatches.Plan(selected, members, size);
        if (parts.Length < 2) throw new ArgumentException("Fixture too small for a split");
        var keep = parts.SelectMany(p => p.Keep).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string dir = Directory.CreateTempSubdirectory("csix-small-").FullName;
        string model = Path.Combine(dir, "test.bdb");
        BridgeEvidence.Copy(Path.Combine((string)job["directory"]!, "source.BDB"), model, stamps);
        using var c = new CsiBridgeCom(ProductConfig.CSiBridge);
        string referenceJob;
        try
        {
            await c.Sta.RunAsync(() =>
            {
                c.Connect("start",visible:false);
                c.Checked("File.OpenFile",new object[]{model});
                if (!string.Equals(c.ModelFile(),model,StringComparison.OrdinalIgnoreCase)) throw new Exception("Wrong model");
                BridgeEvidence.CheckIdentity(identity, BridgeEvidence.Read(c, identity.Bridge));
                foreach (var d in demands.Except(selected))
                    c.Checked("BridgeDesign.Request.Superstructure.DeleteDemand", new object[]{d.Request,d.Set});
                foreach (var combo in Engineering.Names(c,"RespCombo.GetNameList").Where(x => !keep.Contains(x)))
                    c.Checked("RespCombo.Delete",new object[]{combo});
                c.Checked("File.Save",new object[]{""});
                c.Checked("Analyze.RunAnalysis");
                c.Checked("File.Save",new object[]{""});
                c.AnalyzedRevision = c.ModelRevision;
                c.SavedAnalysis = new(model,BridgeEvidence.Inventory(model));
                return true;
            });
            var report = (Dictionary<string,object?>)(await BridgeBatches.Run(c,identity.Bridge,300,size,reverse))!;
            referenceJob = (string)report["job_id"]!;
            Console.WriteLine($"Fixture {id} split {size} reverse {reverse} job {referenceJob}");
        }
        finally { await c.Sta.RunAsync(() => { if (c.IsConnected) c.Disconnect(true); return true; }); }
        string folder = await Run(referenceJob, 360,failurePath);
        BridgeComparison.Run(referenceJob,folder,Path.Combine(folder,"diagnostics"));
        return folder;
    }

    internal static async Task Suite(string family,string id,string destination)
    {
        string type=family switch { "box"=>"CBox2", "tee"=>"CTBeam", "precast"=>"PCComp",
            _=>throw new ArgumentException("Use box, tee or precast") };
        var job=BridgeJob.Get(id);
        if (!job["evidence"]!["types"]!.AsObject().All(t=>((string)t.Value!).StartsWith(type,StringComparison.Ordinal)))
            throw new InvalidDataException("Wrong fixture family");
        if (Directory.Exists(destination)) throw new IOException("Use a new evidence directory");
        Directory.CreateDirectory(destination);
        foreach(int size in new[]{1, family=="box"?2:family=="tee"?4:8})
        {
            string label=size==1?$"bridge-{family}":$"bridge-{family}-s{size}";
            try
            {
                string folder=await Small(id,size,false,Path.Combine(destination,label+".json"));
                File.Copy(Path.Combine(folder,"diagnostics","matrix.json"),Path.Combine(destination,label+".json"));
                File.Copy(Path.Combine(folder,"diagnostics","observations.csv"),Path.Combine(destination,label+".csv"));
                if(size==8)
                {
                    // Exercise a second genuine split without changing the saved input.
                    string four=Path.Combine(destination,"precast4");
                    await Repartition(folder,4,false,four);
                    foreach(string extension in new[]{"json","csv"})
                    {
                        string file=extension=="csv"?"observations.csv":"matrix.json";
                        File.Copy(Path.Combine(four,file),Path.Combine(destination,"bridge-precast-s4."+extension));
                    }
                }
                if(size!=1) continue;
                string reverse=Path.Combine(destination,"reverse");
                await Repartition(folder,size,true,reverse);
                File.Copy(Path.Combine(reverse,"matrix.json"),Path.Combine(destination,label+"-reverse.json"));
                File.Copy(Path.Combine(reverse,"observations.csv"),Path.Combine(destination,label+"-reverse.csv"));
                string unitId=(string)JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder,"reference.json")))!["job_id"]!;
                await BridgeComparison.Units(unitId,destination);
                File.Move(Path.Combine(destination,"units.json"),Path.Combine(destination,$"units-{family}.json"));
            }
            catch(Exception ex)
            {
                BridgeJob.Atomic(Path.Combine(destination,"failure-"+label+".json"),JsonSerializer.Serialize(new {
                    schema_version=1, family, source_job=id, partition_size=size, outcome="unverified",
                    combined_report=false, failure=ex.Message }));
                throw;
            }
        }
    }

    internal static Task<string> Run(string id, int seconds,string? failurePath=null) =>
        BridgeReferenceRun.Run(id, seconds, failurePath==null ? null : dir => ReleaseEvidence.RecordFailure(dir,failurePath));
}
