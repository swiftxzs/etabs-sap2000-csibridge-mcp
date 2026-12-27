using System.Text.Json.Nodes;
using System.Text.Json;
using System.Globalization;
using static CSiBridge.Mcp.SchemaBuilder;
using Row=System.Collections.Generic.Dictionary<string,object?>;

namespace CSiBridge.Mcp;

internal static class EngineeringAudits
{
    internal record Spec(string Product,string Tool,string Tables,string Metrics,string Description);
    internal static readonly Spec[] All=[
        new("etabs","audit_seismic_design","Base Reactions|Modal Participating Mass Ratios|Story Drifts|Story Max Over Avg Drifts|Load Case Definitions - Response Spectrum",
            "FX FY FZ SumUX SumUY Drift Ratio TransAccSF","Base shear, modal participation, story drifts and spectrum scale factors"),
        new("etabs","audit_concrete_design","Concrete Beam Design Summary|Concrete Column Design Summary|Concrete Joint Design Summary",
            "PMMRatio AsTop AsBot AsMin As BarAs VRebar VMajRebar VMinRebar JSMajRatio JSMinRatio BCMajRatio BCMinRatio","Concrete beam, column and joint design ratios, reinforcement and native messages"),
        new("etabs","audit_punching_shear","Punching Shear Data|Punching Shear Design Summary","Ratio DCRatio ShrStrMax ShrStrCap Vu","Punching shear utilization, stresses, critical points and combos"),
        new("etabs","audit_mass_source","Mass Source Definition|Mass Summary by Story|Mass Summary by Diaphragm","Multiplier UX UY UZ MassX MassY","Mass source duplicates, self-mass contributions and floor mass distribution"),
        new("etabs","audit_diaphragms","Joint Assignments - Diaphragms|Area Assignments - Diaphragms|Centers Of Mass And Rigidity|Mass Summary by Diaphragm","MassX MassY XCM YCM XCR YCR","Diaphragm assignments, center offsets and model-wide connectivity"),
        new("etabs","audit_pdelta","P-Delta Option Definition|Analysis Messages","ScaleFactor RelConTol","P-Delta loads, tolerance and solver convergence messages"),
        new("sap2000","audit_steel_design","Steel Design 1 - Summary|Steel Frame Design Summary|Steel Design Summary","Ratio DCRatio PMMRatio PRatio M2Ratio M3Ratio V2Ratio V3Ratio","Steel utilization, controlling combinations and design warnings"),
        new("sap2000","audit_nonlinear_analysis","Analysis Messages|Hinge States|Nonlinear Static|Case - Static 2 - Nonlinear Load Application|Case - Static 4 - Nonlinear Parameters|Case - Static 5 - Nonlinear Stage Definitions|Joint Displacements","StepNum U1 U2 U3 TargetDispl MinNumState MaxNumState U1Plastic U2Plastic U3Plastic R2Plastic R3Plastic","Solver failures, incomplete cases, hinge state counts and plastic demands"),
        new("sap2000","audit_response_spectrum","Case - Response Spectrum|Function - Response Spectrum|Modal Participating Mass Ratios","TransAccSF RotAccSF LoadSF ConstDamp FuncDamp Damping SumUX SumUY","Spectrum function references, damping, scale and participation"),
        new("sap2000","audit_buckling_stability","Buckling Factors|Analysis Messages","ScaleFactor Factor","Signed factors and lowest positive buckling mode"),
        new("csibridge","audit_bridge_rating","Bridge Super Rating|Bridge Rating Results|Bridge Rating -|Member Axial Force Rating","Rating RatingFactor RF","Minimum native rating factors with vehicle, girder and station evidence"),
        new("csibridge","audit_bridge_fatigue","Fatigue|Stress Range","DCRatio StressRange StrRange FatigueRatio Range AllowRange","Fatigue ranges, limits and controlling rows"),
        new("csibridge","audit_bridge_bearings","Support Bearing Demand|Bearing Reactions|Bearing Displacements|Bearing Forces|Bearing Supports","P V2 V3 U1 U2 U3 FZ","Bearing reactions, uplift direction and movement checks"),
        new("csibridge","audit_bridge_deflection","Bridge Object Displacements|Bridge Displacements|Joint Displacements","U3 UZ Deflection","Vertical displacements and optional span-relative screening"),
        new("csibridge","audit_prestress_losses","Prestress 1 - General|Tendon Loads - Tension Force Or Stress|Tendon Forces|Tendon Stresses|Prestress Loss",
            "Force Stress InitialForce EffectiveForce InitialStress EffectiveStress LossEShort LossCreep LossShrink LossSRelax","Tendon inputs, individual losses and paired initial/effective reductions"),
        new("csibridge","audit_construction_sequence","Nonlinear Stage Definitions|Nonlinear Stage Data|Bridge Object Girder Forces|Bridge Object Forces|Joint Displacements",
            "P V2 V3 M2 M3 U1 U2 U3","Stage sequence, operations and per-step demand changes")
    ];
    internal static void Register(McpServer s,CsiBridgeCom c)
    {
        foreach(var spec in All.Where(x=>c.UnifiedMode || x.Product==c.ProductCfg.Key))
        {
            var input=new Dictionary<string,JsonObject>{
                ["case"]=Str("Exact case for case-bearing tables"),["table"]=Str("Exact visible source table"),
                ["filter"]=Object(),["limits"]=Object(),["cursor"]=Int("Source offset",0),["limit"]=Int("Detail rows, 1..500",40)
            };
            if(spec.Tool=="audit_bridge_deflection"){input["span"]=Num("Span in model length units");input["span_ratio"]=Num("User limit denominator");}
            if(spec.Tool=="audit_bridge_bearings") {input["vertical"]=Str("Signed reaction column");input["uplift_sign"]=Str("Positive or negative uplift",["positive","negative"]);}
            if(spec.Tool=="audit_seismic_design"){input["axis"]=Str("Base shear component",["FX","FY"]);input["target_shear"]=Num("User target in model force units");}
            s.AddTool(new McpToolDef{Name=spec.Tool,ReadOnly=true,Idempotent=true,Toolset="inspection",
                Description=spec.Description+". Visible CSI rows. Optional limits are absolute maxima by field. No compliance verdict.",
                InputSchema=SchemaBuilder.Object(input),Handler=a=>c.Sta.RunAsync<object?>(()=>Read(c,spec,a))});
        }
    }

    internal static Row Read(CsiBridgeCom c,Spec spec,JsonObject a)
    {
        if(c.ProductCfg.Key!=spec.Product) throw new ArgumentException("Select "+spec.Product);
        var inv=c.Checked("DatabaseTables.GetAvailableTables").Outputs;
        var keys=CsiBridgeCom.RowsFromColumns(inv,CsiBridgeCom.CountKey(inv)).Select(r=>(string)r["TableKey"]!)
            .Where(k=>spec.Tables.Split('|').Any(t=>k.Contains(t,StringComparison.OrdinalIgnoreCase)))
            .Where(k=>!k.Contains("Overwrites") && !k.Contains("DesReqSuper") && (spec.Tool!="audit_bridge_deflection" || !k.StartsWith("Joint Displacements -")))
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        if(a["table"] is JsonNode table && !keys.Contains((string)table!)) throw new ArgumentException("Unavailable or unrelated table");
        var missing=new List<string>();
        var statuses=new Dictionary<string,int>();
        if(spec.Tool is "audit_nonlinear_analysis" or "audit_pdelta" or "audit_construction_sequence")
            foreach(var x in Verification.Cases(c.Checked("Analyze.GetCaseStatus").Outputs)) statuses[x.Key]=x.Value;
        IEnumerable<(string,int,Row)> Stream()
        {
            foreach(var key in keys.Where(k=>a["table"]==null || k==(string?)a["table"]))
            {
                StaExecutor.Token.ThrowIfCancellationRequested();
                IEnumerable<Row> source;
                try {source=BridgeDemands.DisplayRows(c,key);}
                catch(CsiError ex){missing.Add(key+" - "+ex.Message);continue;}
                int i=0;
                foreach(var r in source) yield return (key,++i,r);
            }
        }
        var summary=Analyze(spec,a,Stream());
        summary["tables"]=keys;summary["unavailable_tables"]=missing;
        summary["units"]=c.GetPresentUnitsName();summary["provenance"]=c.BuildProvenance();
        summary["analysis_state"]=!c.IsModelLocked()?"unlocked":c.AnalyzedRevision==null?"unknown":c.AnalyzedRevision==c.ModelRevision?"current":"stale";
        summary["incomplete_cases"]=statuses.Where(p=>p.Value!=4 && (a["case"]==null || (string?)a["case"]==p.Key)).ToDictionary();
        if(spec.Tool=="audit_diaphragms") summary["connectivity"]=StructuralTools.DiaphragmConnectivity(c);
        return summary;
    }

    internal static Row Analyze(Spec spec,JsonObject a,IEnumerable<(string Table,int Index,Row Data)> source)
    {
        int offset=(int?)a["cursor"]??0,limit=(int?)a["limit"]??40;
        if(offset<0 || limit is <1 or >500) throw new ArgumentException("Invalid page");
        var limits=(a["limits"]?.AsObject()??new()).ToDictionary(p=>p.Key,p=>(double)p.Value!);
        var fields=spec.Metrics.Split(' ').ToHashSet();
        if(limits.Any(p=>!fields.Contains(p.Key) || !double.IsFinite(p.Value) || p.Value<0)) throw new ArgumentException("Expected nonnegative limits for "+spec.Metrics);
        double? span=(double?)a["span"],ratio=(double?)a["span_ratio"],target=(double?)a["target_shear"];
        if(span.HasValue!=ratio.HasValue || span<=0 || ratio<=0 || target<=0 || target!=null && (a["case"]==null || a["axis"]==null))
            throw new ArgumentException("Use positive span and span_ratio, or a positive target_shear with case and axis");
        string? vertical=(string?)a["vertical"],sign=(string?)a["uplift_sign"];
        if((vertical==null)!=(sign==null) || vertical!=null && !fields.Contains(vertical)) throw new ArgumentException("Specify reaction column and uplift_sign together");
        var details=new List<object>();var issues=new List<object>();var counts=new Dictionary<string,int>();
        var extrema=new Dictionary<string,(double Score,double Value,object Source)>();
        var seen=new HashSet<(string,string)>();var centers=new HashSet<(string,string)>();var assigned=new HashSet<(string,string)>();
        var nonlinear=new HashSet<string>();
        var definitions=new HashSet<string>();var requested=new HashSet<string>();
        var states=new Dictionary<string,int>();var skipped=new HashSet<string>();
        var stages=new Dictionary<(string Case,double Step,string Field),double>();
        var stageIds=new Dictionary<string,SortedSet<int>>();
        int total=0,warnings=0,recognized=0;
        void Flag(object src,string issue){ if(++warnings<=100) issues.Add(new{src,issue}); }
        foreach(var (table,index,r) in source)
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            string T(string k)=>r.GetValueOrDefault(k)?.ToString()?.Trim()??"";
            double? N(string k)=>WallAudit.Number(T(k));
            string name=new[]{"OutputCase","LoadCase","Case"}.Select(T).FirstOrDefault(x=>x!="")??"";
            if(name=="" && table.StartsWith("Load Case Definitions")) name=T("Name");
            if(spec.Tool=="audit_nonlinear_analysis")
            {
                if(table.StartsWith("Case - Static ") && name.Length>0) nonlinear.Add(name);
                if(table.StartsWith("Joint Displacements") && !nonlinear.Contains(name) &&
                    !T("CaseType").StartsWith("Non",StringComparison.OrdinalIgnoreCase)) continue;
            }
            if(a["case"] is JsonNode selected && (name!="" || r.ContainsKey("OutputCase") || r.ContainsKey("Case")) && (string?)selected!=name) continue;
            if(a["filter"] is JsonObject filters && filters.Any(p=>!r.ContainsKey(p.Key) || T(p.Key)!=p.Value?.ToString()))continue;
            if(spec.Tool=="audit_bridge_deflection" && table.StartsWith("Joint Displacements") &&
                a["filter"] is not JsonObject { Count: >0 })
            {
                skipped.Add(table+" requires an explicit joint filter");
                continue;
            }
            var src=new{table,source_row=index};
            counts[table]=counts.GetValueOrDefault(table)+1;
            var derived=new Row();
            bool found=false;
            void Extreme(string key,double value,double score)
            {
                if(!double.IsFinite(value))return;
                if(!extrema.TryGetValue(key,out var e) || score>e.Score)extrema[key]=(score,value,new{src,native=r});
            }
            foreach(string field in fields)
            {
                if(T(field)=="")continue;
                if(N(field) is not double value){skipped.Add(table+" / "+field);continue;}
                found=true;
                double abs=Math.Abs(value);
                bool rating=spec.Tool=="audit_bridge_rating";
                Extreme(field,value,rating?-value:abs);
                if(limits.TryGetValue(field,out var max) && abs>max)Flag(src,field+" exceeds supplied limit");
                if(field is "DCRatio" or "PMMRatio" or "FatigueRatio" or "JSMajRatio" or "JSMinRatio" ||
                    field=="Ratio" && spec.Tool is "audit_steel_design" or "audit_punching_shear")
                    if(value>1) Flag(src,field+" exceeds unity");
                if(rating && value<1)Flag(src,"Rating below unity");
                if(spec.Tool=="audit_buckling_stability")
                {
                    if(value>0)Extreme("lowest_positive",value,-value);else Flag(src,"Nonpositive factor, review load direction");
                }
                if(field==vertical && (sign=="positive"?value>0:value<0))Flag(src,"Possible uplift under supplied convention");
                if(span!=null && field is "U3" or "UZ" or "Deflection")
                {
                    derived["absolute_limit"]=span/ratio;
                    if(abs>span/ratio)Flag(src,"Vertical displacement exceeds supplied limit");
                }
                if(spec.Tool=="audit_construction_sequence" && N("StepNum") is double step)
                {
                    var id=(name,step,field);
                    if(!stages.TryGetValue(id,out var old) || abs>Math.Abs(old)) stages[id]=value;
                }
            }
            if(spec.Tool!="audit_bridge_rating" && (T("Status") is "Failed" or "NG" or "Overstressed" or "Fail") || T("Type") is "Warning" or "Error" ||
                T("MsgType") is "Warning" or "Error") Flag(src,T("Status")+" "+T("Message"));
            foreach(string f in new[]{"WarnMsg","ErrMsg","Warning","Error"})
                if(T(f) is not ("" or "No Message" or "No Messages" or "None" or "0"))Flag(src,T(f));
            switch(spec.Tool)
            {
                case "audit_mass_source":
                    if(table.Contains("Source Definition"))
                    {
                        if(T("LoadPattern")!="" && !seen.Add((T("Name"),T("LoadPattern")))) Flag(src,"Repeated source pattern");
                        if(T("SourceSelf")=="Yes" && T("SourceLoads")=="Yes")Flag(src,"Check included pattern self-weight for double counting");
                        if(T("SourceSelf")=="No" && T("SourceLoads")=="No" && T("SourceAdded")=="No")Flag(src,"No enabled mass contribution");
                    }
                    if(table.Contains("by Story") && (N("UX")<=0 || N("UY")<=0)) Flag(src,"Nonpositive lateral story mass");
                    break;
                case "audit_diaphragms":
                    var id=(T("Story"),T("Diaphragm"));
                    if(table.Contains("Assignments"))
                    {
                        if(id.Item2 is "" or "None")Flag(src,"No diaphragm assigned");
                        else if(id.Item2!="From Shell Object")assigned.Add(id);
                    }
                    if(table.Contains("Centers"))
                    {
                        centers.Add(id);
                        foreach(string dir in new[]{"X","Y"}) if(N(dir+"CM") is double cm && N(dir+"CR") is double cr)derived["offset_"+dir]=cm-cr;
                    }
                    break;
                case "audit_response_spectrum":
                    if(table.StartsWith("Function -"))definitions.Add(T("Name"));
                    if(T("Function")!="")requested.Add(T("Function"));
                    if(N("ConstDamp")<0 || N("FuncDamp")<0 || N("Damping")<0)Flag(src,"Negative damping");
                    if(N("TransAccSF")==0 && N("RotAccSF")==0)Flag(src,"Zero input scale factors");
                    break;
                case "audit_nonlinear_analysis":
                    foreach(string f in new[]{"HingeState","HingeStatus","FiberState"})
                        if(T(f)!="")states[f+"="+T(f)]=states.GetValueOrDefault(f+"="+T(f))+1;
                    break;
                case "audit_construction_sequence":
                    if(table.Contains("Stage Definitions") && N("Stage") is double st)
                    {
                        if(!stageIds.TryGetValue(name,out var ids))stageIds[name]=ids=[];
                        if(!ids.Add((int)st)) Flag(src,"Duplicate stage");
                        if(N("Duration")<0)Flag(src,"Negative duration");
                    }
                    break;
                case "audit_bridge_rating":
                    if (T("Status") is not ("" or "OK" or "Success" or "Completed" or "No Messages" or "No Message"))
                        Flag(src,"Inspect rating status "+T("Status"));
                    break;
                case "audit_pdelta":
                    if(N("RelConTol")<=0) Flag(src,"Nonpositive convergence tolerance");
                    break;
                case "audit_prestress_losses":
                    foreach(var f in new[]{"Stress","Force"})
                        if(N("Initial"+f) is double first && N("Effective"+f) is double last && first>0)
                        {
                            derived["loss_fraction_"+f]=(first-last)/first;
                            if(last>first)Flag(src,"Effective "+f+" exceeds initial");
                        }
                    break;
                case "audit_bridge_fatigue":
                    if(N("StressRange")>N("AllowRange"))Flag(src,"Stress range exceeds native allowance");
                    break;
            }
            if(found)recognized++;
            if(total++>=offset && details.Count<limit) details.Add(new{src,native=r,derived});
        }
        foreach(var x in requested.Except(definitions))Flag(x,"Spectrum function absent from visible definitions");
        foreach(var x in assigned.Except(centers))Flag(new{story=x.Item1,diaphragm=x.Item2},"No visible center row");
        foreach(var (name,ids) in stageIds)
            if(!ids.SequenceEqual(Enumerable.Range(1,ids.Count)))Flag(name,"Stage numbering gap");
        var changes=new List<object>();
        foreach(var group in stages.GroupBy(p=>(p.Key.Case,p.Key.Field)))
        {
            double? prior=null;
            foreach(var p in group.OrderBy(p=>p.Key.Step))
            {
                changes.Add(new{group.Key.Case,group.Key.Field,p.Key.Step,peak=p.Value,change_in_peak=p.Value-prior});
                prior=p.Value;
            }
        }
        double? scale=null;
        if(target!=null && extrema.TryGetValue((string)a["axis"]!,out var shear) && shear.Score>0)scale=target/shear.Score;
        return new(){["available"]=total>0,["total"]=total,["metrics_available"]=recognized>0,["evidence_state"]=total==0?"no_matching_rows":recognized==0?"no_recognized_metrics":"metrics_present",["rows_with_metrics"]=recognized,["counts"]=counts,
            ["metrics"]=extrema.ToDictionary(p=>p.Key,p=>new{value=p.Value.Value,source=p.Value.Source}),
            ["suggested_scale_multiplier"]=scale,["state_counts"]=states,["step_peaks"]=changes.Take(500),["peak_count"]=changes.Count,
            ["issues"]=issues,["issue_count"]=warnings,["unreadable"]=skipped,["rows"]=details,
            ["next_cursor"]=offset+details.Count<total?offset+details.Count:null,
            ["scope"]="Visible native rows only. Absolute extrema except minimum ratings and lowest positive buckling. Missing evidence is unknown. No code verdict."};
    }
}
