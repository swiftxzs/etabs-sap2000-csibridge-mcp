using static CSiBridge.Mcp.SchemaBuilder;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Security.Cryptography;
using Row=System.Collections.Generic.Dictionary<string,object?>;
namespace CSiBridge.Mcp;

internal static partial class StructuralTools
{
    internal static readonly string[] ExtraReads=["audit_mesh_quality","render_model_3d","preview_load_combinations","optimize_sections"];
    internal static object DiaphragmConnectivity(CsiBridgeCom c)=>Audit(c,"check_connectivity",new JsonObject());
    static string Fingerprint(object o)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(o)));

    internal static void RegisterExtensions(McpServer server,CsiBridgeCom c)
    {
        RegisterSolver(server,c);
        void Tool(string name,string description,Dictionary<string,JsonObject> schema,string[] required,Func<JsonObject,object> run,bool write=false)
        {
            server.AddTool(new McpToolDef{Name=name,Description=description,Toolset=write?"modeling":"inspection",ReadOnly=!write,
                InputSchema=SchemaBuilder.Object(schema,required),Handler=a=>c.Sta.RunAsync<object?>(()=>run(a))});
        }
        foreach(bool preview in new[]{true,false})
        {
            Dictionary<string,JsonObject> props=new(){
                ["template"]=Str("Versioned template",["linear-v1","envelope-v1"]),
                ["combinations"]=ArrayOf("object","New name and factors object mapping exact case names to factors")
            };
            if(!preview)props["approved_plan"]=Str("Digest of preview");
            Tool(preview?"preview_load_combinations":"create_load_combinations","Preview or create explicit factored case combinations. Existing names rejected.",
                props,props.Keys.ToArray(),a=>CombinationPlan(c,a,preview),!preview);
        }
        if(c.ProductCfg.IsSap2000 || c.UnifiedMode)
            Tool("generate_industrial_structure","Preview by default. Supply approved_plan to create a braced pitched-roof hall in empty SAP2000.",
                new(){["section"]=Str("Frame section"),["bays"]=Int("Longitudinal bays"),["spacing"]=Num("Longitudinal spacing"),
                ["span"]=Num("Transverse span"),["height"]=Num("Eave height"),["rise"]=Num("Roof rise"),["truss"]=Bool("Triangulated roof"),
                ["braced"]=Bool("Side bracing"),["approved_plan"]=Str("Current digest")},["section","bays","spacing","span","height","rise"],a=>Hall(c,a),true);
        Tool("optimize_sections","Rank previously evaluated candidates by mass or cost after utilization and displacement limits. No writes.",
            new(){["candidates"]=ArrayOf("object","section, utilization, displacement, mass, cost, source"),
                ["max_utilization"]=Num("Positive ratio limit"),["max_displacement"]=Num("Positive absolute displacement limit"),
                ["objective"]=Str("Minimize",["mass","cost"]),["units"]=Str("Current units")},
            ["candidates","max_utilization","max_displacement","objective","units"],a=>Optimize(a,c.GetPresentUnitsName(),Names(c,"PropFrame")));
        Tool("audit_mesh_quality","Check area polygons for duplicate faces, distortion, free edges, nonmanifold edges and hanging joints.",
            new(){["max_aspect"]=Num("Maximum edge length ratio",8),["tolerance"]=Num("Joint tolerance in model units",1e-6)},[],a=>MeshAudit(c,a));
        Tool("render_model_3d","Export an interactive local HTML viewer, revision delta, frame overlays and changed-object snapshot.",
            new(){["baseline"]=Str("Previous snapshot ID"),["overlay"]=Str("Result",["deformed","M3","V2","P","utilization"]),
                ["case"]=Str("Case or combo for result overlay"),["scale"]=Num("Positive displacement magnifier")},[],a=>ExportScene(c,a));
        if(c.ProductCfg.IsBridge || c.UnifiedMode)
            Tool("render_influence_line","Plot one influence ordinate series from a visible influence table or supplied ordered x,y pairs. No inferred loads.",
                new(){["table"]=Str("Exact influence table"),["filter"]=Object(),["x_field"]=Str("Station field"),["y_field"]=Str("Ordinate field"),
                    ["points"]=ArrayOf("object","Explicit x,y pairs"),["label"]=Str("Response and ordinate units")},["label"],a=>Influence(c,a));
    }

    internal static object Optimize(JsonObject a,string? units,List<string> sections)
    {
        string objective=(string)a["objective"]!;
        double max=(double)a["max_utilization"]!,disp=(double)a["max_displacement"]!;
        if(units==null || (string?)a["units"]!=units || objective is not ("mass" or "cost") || !(max>0 && disp>0))
            throw new ArgumentException("Check units, objective and positive limits");
        var options=a["candidates"]!.AsArray();
        if(options.Count is <1 or >1000)throw new ArgumentException("Use 1..1000 analyzed candidates");
        var evaluated=options.Select(p=>{
            string section=(string)p!["section"]!;
            double u=(double)p["utilization"]!,d=Math.Abs((double)p["displacement"]!),value=(double)p[objective]!;
            if(!sections.Contains(section) || string.IsNullOrWhiteSpace((string?)p["source"]) || u<0 || value<=0 || !double.IsFinite(u+d+value))
                throw new ArgumentException("Unknown section, missing source or invalid measurements");
            return new {section,objective_value=value,utilization=u,displacement=d,feasible=u<=max && d<=disp,source=(string)p["source"]!};
        }).OrderBy(p=>p.objective_value).ThenBy(p=>p.utilization).ToArray();
        return new {units,objective,best=evaluated.FirstOrDefault(p=>p.feasible),evaluated,
            scope="User-supplied results for comparable designs only. No reanalysis or section changes."};
    }

    static object CombinationPlan(CsiBridgeCom c,JsonObject a,bool preview)
    {
        var cases=Names(c,"LoadCases");var taken=Names(c,"RespCombo").Concat(cases).ToHashSet(CI);
        var entries=a["combinations"]!.AsArray();
        int type=(string)a["template"]! switch {"linear-v1"=>0,"envelope-v1"=>1,_=>throw new ArgumentException("Unknown template")};
        if(entries.Count is <1 or >100)throw new ArgumentException("Use 1..100 combinations");
        var definitions=entries.Select(node=>{
            string name=(string)node!["name"]!;
            if(string.IsNullOrWhiteSpace(name)||name.Trim()!=name||!taken.Add(name))throw new ArgumentException("Invalid or existing name "+name);
            var factors=node["factors"]!.AsObject().ToDictionary(p=>p.Key,p=>(double)p.Value!);
            if(factors.Count is <1 or >100 || factors.Any(p=>!cases.Contains(p.Key)||!double.IsFinite(p.Value)||p.Value==0))
                throw new ArgumentException("Expected existing analysis cases with nonzero finite factors");
            return new{name,factors};
        }).ToArray();
        var plan=new{template=a["template"],type,definitions,model=c.ModelFile(),session=c.ModelSession,revision=c.ModelRevision,units=c.GetPresentUnitsName()};
        string digest=Fingerprint(plan);
        if(preview)return new{plan,approved_plan=digest};
        if((string?)a["approved_plan"]!=digest)throw new ArgumentException("Preview current combinations first");
        foreach(var def in definitions)
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            c.Checked("RespCombo.Add",new object[]{def.name,type});
            foreach(var pair in def.factors)c.Checked("RespCombo.SetCaseList",new object[]{def.name,0,pair.Key,pair.Value});
            var r=Call(c,"RespCombo.GetCaseList",def.name);
            var names=Strings(r,"CName");var factors=(List<object?>)r["SF"]!;
            if(names.Length!=def.factors.Count || names.Distinct().Count()!=names.Length ||
                ((List<object?>)r["CNameType"]!).Any(t=>t is not 0) ||
                names.Where((n,i)=>!def.factors.TryGetValue(n,out double x)||Math.Abs(Coordinate(factors[i])-x)>1e-10).Any())
                throw new CsiError("Combination read-back mismatch "+def.name,CsiErrorCode.VERIFICATION_FAILED);
        }
        return new Row{["plan"]=plan,["verified"]=definitions.Length};
    }

    internal static List<Member> HallMembers(int bays,double spacing,double span,double height,double rise,bool truss,bool braced)
    {
        if(bays is <1 or >100 || new[]{spacing,span,height,rise}.Any(v=>v<=0 || !double.IsFinite(v*100)))
            throw new ArgumentException("Invalid hall dimensions");
        var members=new List<Member>();
        double[] P(int i,double x,double z)=>[x,i*spacing,z];
        for(int i=0;i<=bays;i++)
        {
            var ridge=P(i,span/2,height+rise);var mid=P(i,span/2,height);
            if(truss)members.Add(new(mid,ridge));
            if(i>0)members.Add(new(P(i-1,span/2,height+rise),ridge));
            foreach(var x in new[]{0d,span})
            {
                var eave=P(i,x,height);
                members.Add(new(P(i,x,0),eave));members.Add(new(eave,ridge));
                if(truss)members.Add(new(eave,mid));
                if(i>0)members.Add(new(P(i-1,x,height),eave));
                if(braced && i>0)members.Add(i%2==0?new(P(i-1,x,height),P(i,x,0)):new(P(i-1,x,0),eave));
            }
        }
        return members;
    }
    static object Hall(CsiBridgeCom c,JsonObject a)
    {
        if(!c.ProductCfg.IsSap2000 || c.IsModelLocked() || new[]{"FrameObj","PointObj","AreaObj"}.Any(t=>Names(c,t).Count>0))
            throw new ArgumentException("Use empty unlocked SAP2000");
        var members=HallMembers((int)a["bays"]!,(double)a["spacing"]!,(double)a["span"]!,(double)a["height"]!,(double)a["rise"]!,
            (bool?)a["truss"]??false,(bool?)a["braced"]??true);
        string section=(string)a["section"]!;
        if(!Names(c,"PropFrame").Contains(section))throw new ArgumentException("Unknown section");
        var plan=new{section,properties=FrameDefinition(c,section),members,units=c.GetPresentUnitsName(),session=c.ModelSession,revision=c.ModelRevision,
            model=c.ModelFile(),scope="Rigid-connected geometry only. Specify releases, supports, cladding and loads independently."};
        string digest=Fingerprint(plan);
        if(a["approved_plan"]==null)return new{plan,approved_plan=digest};
        if((string?)a["approved_plan"]!=digest)throw new ArgumentException("Preview updated hall before writing");
        List<string> ids=[];
        foreach(var m in members)
        {
            StaExecutor.Token.ThrowIfCancellationRequested();
            var id=(string)c.Checked("FrameObj.AddByCoord",new object[]{m.Start[0],m.Start[1],m.Start[2],m.End[0],m.End[1],m.End[2],"",section}).Outputs["Name"]!;
            ids.Add(id);
            var ends=Points(c,"frame",id);
            if(Distance(m.Start,Position(c,ends[0]))>1e-8 || Distance(m.End,Position(c,ends[1]))>1e-8 ||
                (string?)Call(c,"FrameObj.GetSection",id)["PropName"]!=section)throw new InvalidDataException("Hall read-back failed "+id);
        }
        return new Row{["frames"]=ids,["plan"]=plan};
    }
}
