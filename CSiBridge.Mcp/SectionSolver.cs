using System.Text.Json.Nodes;
using static CSiBridge.Mcp.SchemaBuilder;
using Row = System.Collections.Generic.Dictionary<string,object?>;

namespace CSiBridge.Mcp;

internal static partial class StructuralTools
{
    internal static void RegisterSolver(McpServer server,CsiBridgeCom source)
    {
        server.AddTool(new McpToolDef {
            Name="solve_section_candidates", Toolset="modeling",
            Description="Run analysis and steel design for each section on isolated copies of the last saved model. Rank by member mass or supplied cost. Requires confirm_execution. No change to the active model.",
            InputSchema=SchemaBuilder.Object(new(){
                ["frames"]=ArrayOf("string","Steel frame IDs to resize together"),
                ["sections"]=ArrayOf("string","1..12 existing steel section names"),
                ["case"]=Str("Enabled case for displacement"),
                ["joint"]=Str("Displacement monitoring joint ID"),
                ["component"]=Str("Global or joint local translation component per CSI",["U1","U2","U3"]),
                ["units"]=Str("Present CSI units"),
                ["max_utilization"]=Num("Maximum steel design ratio"),
                ["max_displacement"]=Num("Maximum absolute translation"),
                ["costs"]=Object()
            },["frames","sections","case","joint","component","units","max_utilization","max_displacement"]),
            Handler=async a=>{
                var target=await source.Sta.RunAsync(()=>(File:source.ModelFile(),Units:source.GetPresentUnitsName(),Product:source.ProductCfg));
                string file=target.File??throw new ArgumentException("Save the source first");
                if(!File.Exists(file) || target.Units!=(string?)a["units"] || target.Units==null)
                    throw new ArgumentException("Check saved file and present units");
                var frames=Ids(a,"frames",500);
                var sections=Ids(a,"sections",12);
                string load=(string)a["case"]!,joint=(string)a["joint"]!,component=(string)a["component"]!;
                double u=(double)a["max_utilization"]!,d=(double)a["max_displacement"]!;
                var costs=a["costs"]?.AsObject();
                if(component is not ("U1" or "U2" or "U3") || !(u>0 && d>0 && double.IsFinite(u+d)) ||
                   costs!=null && (costs.Count!=sections.Length || sections.Any(s=>costs[s]==null || !((double)costs[s]!>0 && double.IsFinite((double)costs[s]!)))))
                    throw new ArgumentException("Check component, limits and positive total cost per candidate");
                string hash=BridgeEvidence.Hash(file);
                var dir=Directory.CreateTempSubdirectory("csix-sections-");
                using var worker=new CsiBridgeCom(target.Product);
                try
                {
                    return await worker.Sta.RunAsync<object?>(()=>{
                        try
                        {
                            worker.Connect("start",programPath:Path.Combine(worker.InstallDir,target.Product.ProcessName+".exe"),visible:false);
                            List<Trial> trials=[];
                            foreach(string section in sections)
                            {
                                StaExecutor.Token.ThrowIfCancellationRequested();
                                McpServer.ReportProgress(trials.Count,sections.Length,"Solving "+section);
                                string copy=Path.Combine(dir.FullName,"trial"+trials.Count+target.Product.FileExt);
                                File.Copy(file,copy);
                                if(BridgeEvidence.Hash(copy)!=hash) throw new InvalidDataException("Saved source changed");
                                File.SetAttributes(copy,FileAttributes.Normal);
                                worker.Checked("File.OpenFile",new object[]{copy});
                                if(!string.Equals(copy,worker.ModelFile(),StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidDataException("Unexpected worker target");
                                worker.ResetModelSession();
                                worker.Checked("SetPresentUnits",new object[]{CsiBridgeCom.Units[target.Units]});
                                if(worker.GetPresentUnitsName()!=target.Units) throw new InvalidDataException("Worker units mismatch");
                                trials.Add(SolveTrial(worker,frames,section,load,joint,component,u,d,(double?)costs?[section]));
                            }
                            if(BridgeEvidence.Hash(file)!=hash) throw new InvalidDataException("Source changed during search");
                            McpServer.ReportProgress(trials.Count,trials.Count,"Section trials complete");
                            return new Row { ["source_sha256"]=hash,["units"]=target.Units,["objective"]=costs==null?"mass":"cost",
                                ["evaluated"]=trials,["best"]=trials.Where(t=>t.feasible).OrderBy(t=>t.cost??t.mass).FirstOrDefault(),
                                ["scope"]="Last saved file only. Gross member mass in consistent model units. Steel checks cover selected frames and the displacement check covers one joint and case. Review native warnings." };
                        }
                        finally { StaExecutor.Cleanup(()=>{if(worker.IsConnected)worker.Disconnect(true);}); }
                    });
                }
                finally
                {
                    try { dir.Delete(true); } catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("Retained section trials "+dir.FullName); }
                }
            }
        });
    }

    static string[] Ids(JsonObject a,string key,int max)
    {
        var ids=a[key]!.AsArray().Select(v=>(string)v!).ToArray();
        if(ids.Length<1 || ids.Length>max || ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(CI).Count()!=ids.Length)
            throw new ArgumentException("Invalid or duplicate "+key);
        return ids;
    }

    sealed record Trial(string section,double mass,double? cost,double utilization,double displacement,
        bool feasible,List<Row> design,string load,string joint,string component);

    static Trial SolveTrial(CsiBridgeCom c,string[] frames,string section,string load,string joint,string component,double u,double d,double? cost)
    {
        if(c.IsModelLocked()) c.Checked("SetModelIsLocked",new object[]{false});
        var selected=Verification.SelectCases(Verification.RunFlags(c.Checked("Analyze.GetRunCaseFlag").Outputs),null);
        if(!selected.Contains(load) || !Names(c,"PointObj").Contains(joint) || !Names(c,"PropFrame").Contains(section) ||
            frames.Except(Names(c,"FrameObj")).Any()) throw new ArgumentException("Unknown frame, section, joint or disabled case");
        var material=(string)Call(c,"PropFrame.GetMaterial",section)["MatProp"]!;
        if(Convert.ToInt32(Call(c,"PropMaterial.GetTypeOAPI",material)["MatType"],System.Globalization.CultureInfo.InvariantCulture)!=1)
            throw new ArgumentException("Use a steel section: "+section);
        double area=Coordinate(Call(c,"PropFrame.GetSectProps",section)["Area"]);
        double density=Coordinate(Call(c,"PropMaterial.GetWeightAndMass",material)["M"]);
        double length=0;
        foreach(string frame in frames)
        {
            var ends=Points(c,"frame",frame);
            length+=Distance(Position(c,ends[0]),Position(c,ends[1]));
            c.Checked("FrameObj.SetSection",new object[]{frame,section});
            if((string?)Call(c,"FrameObj.GetSection",frame)["PropName"]!=section) throw new InvalidDataException("Section assignment failed");
        }
        double mass=area*density*length;
        if(!(mass>0 && double.IsFinite(mass))) throw new InvalidDataException("Missing section mass");
        c.Checked("Analyze.RunAnalysis");
        Verification.RequireFinished(Verification.Cases(c.Checked("Analyze.GetCaseStatus").Outputs),selected);
        c.Checked("DesignSteel.StartDesign");
        var design=new List<Row>();
        foreach(string frame in frames)
        {
            if((string?)Call(c,"DesignSteel.GetDesignSection",frame)["PropName"]!=section)
                throw new InvalidDataException("Analysis and design sections differ for "+frame);
            var summary=c.Checked("DesignSteel.GetSummaryResults",new Row {["Name"]=frame,["ItemType"]=0}).Outputs;
            var rows=CsiBridgeCom.RowsFromColumns(summary,"NumberItems");
            if(rows.Count==0 || rows.Any(r=>(string?)r["FrameName"]!=frame || string.IsNullOrWhiteSpace((string?)r["ComboName"]) ||
                r["Ratio"]==null || !(Coordinate(r["Ratio"])>0) || !double.IsFinite(Coordinate(r["Ratio"]))))
                throw new InvalidDataException("Missing steel check for "+frame);
            design.AddRange(rows);
        }
        c.Checked("Results.Setup.DeselectAllCasesAndCombosForOutput");
        c.Checked("Results.Setup.SetCaseSelectedForOutput",new object[]{load});
        var results=CsiBridgeCom.RowsFromColumns(c.Checked("Results.JointDispl",new object[]{joint,0}).Outputs,"NumberResults");
        double disp=results.Where(r=>(string?)r["LoadCase"]==load && (string?)r["Obj"]==joint && r[component]!=null)
            .Select(r=>Math.Abs(Coordinate(r[component]))).DefaultIfEmpty(double.NaN).Max();
        if(!double.IsFinite(disp)) throw new InvalidDataException("No displacement for monitored joint and case");
        double ratio=design.Max(r=>Coordinate(r["Ratio"]));
        bool error=design.Any(r=>r.GetValueOrDefault("ErrorSummary")?.ToString()?.Trim() is not (null or "" or "No Message" or "No Messages" or "0"));
        return new(section,mass,cost,ratio,disp,!error && ratio<=u && disp<=d,design,load,joint,component);
    }
}
