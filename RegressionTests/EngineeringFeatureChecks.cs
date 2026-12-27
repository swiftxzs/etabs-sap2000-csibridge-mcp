using CSiBridge.Mcp;
using System.Text.Json;
using System.Text.Json.Nodes;
using static CSiBridge.Mcp.BridgeBatches;

internal static class EngineeringFeatureChecks
{
    static void Check(bool ok,string message)
    {
        if(!ok) throw new Exception(message);
    }

    static void Reject(Action act)
    {
        try { act(); }
        catch(Exception e) when(e is ArgumentException or CsiError or InvalidDataException) { return; }
        throw new Exception("Invalid engineering input accepted");
    }

    internal static void Run()
    {
        void Audit(string tool,string table,Dictionary<string,object?> data,int expected,JsonObject? args=null)
        {
            var spec=EngineeringAudits.All.Single(t=>t.Tool==tool);
            var result=EngineeringAudits.Analyze(spec,args??new(),[(table,1,data)]);
            Check((int)result["issue_count"]! == expected && (bool)result["metrics_available"]!,tool+" evidence mismatch");
        }
        Audit("audit_steel_design","Steel Design 1 - Summary Data",new(){["Ratio"]="0,703465",["WarnMsg"]="No Messages",["ErrMsg"]="No Messages"},0);
        Audit("audit_punching_shear","Punching Shear Data",new(){["Ratio"]="1.05"},1);
        Audit("audit_concrete_design","Concrete Column Design Summary",new(){["PMMRatio"]="1.3"},1);
        Audit("audit_pdelta","P-Delta Option Definition",new(){["RelConTol"]="0"},1);
        Audit("audit_seismic_design","Base Reactions",new(){["FX"]="-12"},1,JsonNode.Parse("""{"limits":{"FX":10}}""")!.AsObject());
        Audit("audit_mass_source","Mass Summary by Story",new(){["UX"]="0",["UY"]="20"},1);
        Audit("audit_diaphragms","Centers Of Mass And Rigidity",new(){["XCM"]="2",["XCR"]="1"},0);
        Audit("audit_nonlinear_analysis","Hinge States",new(){["StepNum"]="3",["Type"]="Error"},1);
        Audit("audit_response_spectrum","Case - Response Spectrum",new(){["Damping"]="-0.1"},1);
        Audit("audit_buckling_stability","Buckling Factors",new(){["ScaleFactor"]="-2"},1);
        Audit("audit_bridge_bearings","Bearing Reactions",new(){["FZ"]="-4"},1,new(){["vertical"]="FZ",["uplift_sign"]="negative"});
        Audit("audit_bridge_deflection","Bridge Displacements",new(){["U3"]="-0.12"},1,new(){["span"]=20d,["span_ratio"]=500d});
        Audit("audit_bridge_fatigue","Fatigue",new(){["StressRange"]="40",["AllowRange"]="35"},1);
        Audit("audit_prestress_losses","Prestress Loss",new(){["InitialForce"]="100",["EffectiveForce"]="101"},1);
        Audit("audit_construction_sequence","Bridge Object Forces",new(){["StepNum"]="1",["P"]="-12"},0);
        var rating=EngineeringAudits.All.Single(s=>s.Tool=="audit_bridge_rating");
        var evidence=EngineeringAudits.Analyze(rating,new(){["limit"]=1},[
            ("Bridge Rating Results",1,new(){["RF"]="1.5"}),
            ("Bridge Rating Results",2,new(){["RF"]="0.85"})]);
        var values=JsonSerializer.SerializeToNode(evidence)!;
        Check((double?)values["metrics"]!["RF"]!["value"]==0.85 && (int?)values["issue_count"]==1 &&
            (int?)values["next_cursor"]==1, "Global rating across pages");
        Reject(()=>EngineeringAudits.Analyze(rating,new(){["limits"]=new JsonObject {["bad"]=1d}},[]));
        var selected=StructuralTools.Optimize(JsonNode.Parse("""
            {"units":"kN_m_C","objective":"mass","max_utilization":1,"max_displacement":0.01,
            "candidates":[{"section":"A","source":"case","mass":1,"utilization":1.2,"displacement":0},
                          {"section":"B","source":"case","mass":2,"utilization":0.9,"displacement":-0.005}]}
            """)!.AsObject(),"kN_m_C",["A","B"]);
        Check((string?)JsonSerializer.SerializeToNode(selected)!["best"]!["section"]=="B","Feasible candidate");
        var g=StructuralTools.BuildingGrid(2,3,4,5,6,3,true);
        Check(g.Members.Count==116 && g.Joints==60 && g.Floors.Count==24,"3D counts");
        Check(g.Members.Select(m=>string.Join(",",m.Start)+"-"+string.Join(",",m.End)).Distinct().Count()==116,"Duplicate members");
        Check(g.Floors[^1][2].SequenceEqual(new[]{10d,18,12}),"Slab elevation");
        Check(StructuralTools.BuildingGrid(1,1,1,4,5,3,false).Floors.Count==0,"No slabs");
        Reject(()=>StructuralTools.BuildingGrid(100,100,1,1,1,1,true));
        Reject(()=>StructuralTools.BuildingGrid(2,3,4,double.NaN,1,1,true));

        var pier=WallAudit.Inspect("Pier Design Summary",3,new(){
            ["Story"]="L1",["Pier"]="P1",["ReinfPcent"]="1,8%",["CurrPcent"]="1.2",["DCRatio"]="1,01",
            ["StrCompLft"]="21",["StrLimitLft"]="20",["CDepthRight"]="0.21",["CLimitRight"]="0.22",["BZoneL"]="0.4"});
        Check(((List<string>)pier["issues"]!).Count==3 && (double?)pier["dc_ratio"]==1.01,"Pier audit");
        var live=WallAudit.Inspect("Shear Wall Pier Design Summary - ACI 318-19",2,new(){
            ["Story"]="STORY1",["Pier"]="P1",["Station"]="Bottom",["DCRatio"]="1,176",
            ["StrCompLft"]="0",["StrLimitLft"]="0",["WarnMsg"]="No Message",["ErrMsg"]="Design Inadequate"});
        Check((double?)live["dc_ratio"]==1.176 && ((List<string>)live["issues"]!).Count==2 &&
            ((List<string>)live["evidence_gaps"]!).Count==2,"Zero boundary limits must remain unknown");
        var spandrel=JsonSerializer.SerializeToNode(WallAudit.Inspect("Spandrel Design Summary",1,new(){
            ["TopRebarRat"]="0.02",["TopRebarCmb"]="ULS1",["ShearCombo"]="ULS2",["BotRebarRat"]="0,01"}))!;
        Check(spandrel["dc_ratio"]==null && (string?)spandrel["governing_combinations"]!["ShearCombo"]=="ULS2" &&
            (double?)spandrel["metrics"]!["BotRebarRat"]==.01,"Spandrel results");
        Check(WallAudit.Number("1,2.3")==null && WallAudit.Number("NaN")==null,"Invalid native metric");
        Check(WallAudit.Screen(new())==null,"No implicit screening");
        var input=new JsonObject {["pier"]="P1",["story"]="L1",["rho_h"]=.0025,["rho_v"]=.002,["standard"]="ACI318-11"};
        var aci=JsonSerializer.SerializeToNode(WallAudit.Screen(input))!;
        Check((bool?)aci["below_vertical"]==true && (bool?)aci["below_horizontal"]==false,"ACI minimum");
        input["standard"]="EC2-2004"; input["rho_v"]=.012;
        var ec=JsonSerializer.SerializeToNode(WallAudit.Screen(input))!;
        Check((double?)ec["min_horizontal"]==.003 && (bool?)ec["below_horizontal"]==true,"EC2 horizontal minimum");
        input.Remove("story");
        Reject(()=>WallAudit.Screen(input));

        Demand[] demands=[new("R","Mdc Combo","Mdc"),new("R","Mdnc Combo","Mdnc"),new("R","A","C1"),new("R","B","C2")];
        Member[] members=demands.Select(d=>new Member(d.Combo,"G","Staged Const","1","Linear")).ToArray();
        var parts=Plan(demands,members,1,true);
        Check(parts.Length==2 && parts.All(p=>p.Demands.Length==3 && p.Keep.IsSupersetOf(["Mdc","Mdnc"])),"Steel dependency retention");
        Reject(()=>Plan(demands[1..],members,1,true));
        Reject(()=>Plan([demands[0] with {Combo="Mdnc"},..demands[1..]],members,1,true));

        var k=new BridgeControls.Location("T","R","6","Before","G","","","DemandMin");
        BridgeDiagnostics.Control C(string name,double value)=>new(k,name,"S","",value,new(){{"ResistNeg",0}},1,[]);
        var reference=new Dictionary<BridgeControls.Location,List<BridgeControls.Record>>{
            [k]=[new(0,"ref",3,"D3","S","",4,new(){{"ResistNeg",0}})]};
        Reject(()=>BridgeDiagnostics.Reconcile([C("D1",4),C("D2",4)],reference));
        Reject(()=>BridgeDiagnostics.Reconcile([C("D3",4),C("D1",3)],reference));
        Reject(()=>BridgeDiagnostics.Reconcile([C("D3",4) with {Associated=new(){{"ResistNeg",2}}}],reference));
        var raw=BridgeDiagnostics.AcrossBatches([C("A",-3),C("B",-3),C("C",2)]);
        Check(raw.Length==2 && raw.All(c=>c.ReferenceRows==null && c.Ties==2 && c.Value==-3),"Signed provisional minimum and ties");
        var ties=BridgeDiagnostics.Reconcile([C("D1",4),C("D2",4),C("D3",4),C("D4",5)],reference);
        Check(ties.Length==3 && ties.All(c=>c.Ties==3) && ties.Single(c=>c.DemandSet=="D3").ReferenceRows!.Single()==3,"Controller recovery");
        Console.WriteLine("Building, wall, staged steel and reference envelope checks passed.");
    }
}
