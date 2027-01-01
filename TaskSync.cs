using System.Text.Json;
using System.Text.Json.Nodes;

namespace MoreMAA;

[Flags]
internal enum Parts { Order=1, Fight=2, Base=4, Recruit=8, Shop=16, Reward=32 }

internal static class TaskSync
{
    private sealed record Rule(Parts Part, string Fields);
    private static readonly Dictionary<string,Rule> Allowed=new()
    {
        ["StartUp"]=new(0,""),
        ["Fight"]=new(Parts.Fight,"StagePlan EnableTargetDrop DropId DropCount IsInventoryTarget EnableTimesLimit TimesLimit Series UseCustomAnnihilation AnnihilationStage HideUnavailableStage IsStageManually UseOptionalStage StageResetMode UseWeeklySchedule WeeklySchedule"),
        ["Infrast"]=new(Parts.Base,"UsesOfDrones DormThreshold DormTrustEnabled DormFilterNotStationed ReceptionMessageBoard ReceptionClueExchange SendClue ContinueTraining FiammettaTarget1 FiammettaTarget2 FiammettaRecoveryEnabled UsePinusSylvestris UseWorldlyPlight UseAbyssalHunter RoomList"),
        ["Recruit"]=new(Parts.Recruit,"MaxTimes ExtraTagMode Level3PreferTags PreferTagEnabled PreserveTagList PreserveTagEnabled RefreshLevel3 ForceRefresh Level3Choose Level3RecruitmentPermitReserveEnabled Level3RecruitmentPermitReserve Level4Choose Level5Choose Level6Choose Level3Time Level4Time Level5Time"),
        ["Mall"]=new(Parts.Shop,"Shopping CreditFight CreditFightFormation CreditFightOnceADay VisitFriends VisitFriendsOnceADay FirstList BlackList ShoppingIgnoreBlackListWhenFull OnlyBuyDiscount ReserveMaxCredit"),
        ["Award"]=new(Parts.Reward,"Award Mail Orundum Mining SpecialAccess SignInEvent"),
        ["UserDataUpdate"]=new(0,""),["SwitchTheme"]=new(0,"")
    };
    private static string Config(Row r)=>Path.Combine(r.Dir,"config","gui.new.json");
    private static string Plan(Row r)=>Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(r.Dir))!,"sync",r.S.Key+".json");
    internal static bool Pending(Row row)=>File.Exists(Plan(row));
    private static JsonObject Active(JsonObject root)
    {
        if(root["ConfigVersion"]?.GetValue<int>()!=1 || root["Current"]?.GetValue<string>() is not string name ||
           root["Configurations"]?[name] is not JsonObject profile || profile["TaskQueue"] is not JsonArray)
            throw new InvalidDataException("无法识别当前任务配置，未覆盖。");
        return profile;
    }
    private static JsonNode? Copy(JsonNode? value)=>value==null?null:JsonNode.Parse(value.ToJsonString());
    private static IEnumerable<(string Key,string Kind,JsonObject Task)> Enumerate(JsonArray a)
    {
        Dictionary<string,int> counts=new();
        foreach(var item in a.OfType<JsonObject>())
        {
            string kind=item["TaskType"]?.GetValue<string>()??"";
            if(!Allowed.ContainsKey(kind) || item["$type"]?.GetValue<string>()!=kind+"Task")continue;
            int n=counts[kind]=counts.GetValueOrDefault(kind)+1;
            yield return ($"{kind}/{n}",kind,item);
        }
    }

    internal static JsonObject PlanFor(JsonObject from,Parts options)
    {
        if(options==0)throw new InvalidDataException("请选择同步项目。");
        var items=new JsonArray();
        foreach(var (id,kind,t) in Enumerate(Active(from)["TaskQueue"]!.AsArray()))
        {
            var values=new JsonObject();
            var rule=Allowed[kind];
            if((options&rule.Part)!=0)
                foreach(var k in rule.Fields.Split(' ',StringSplitOptions.RemoveEmptyEntries))
                    if(t.ContainsKey(k))values[k]=Copy(t[k]);
            if(options.HasFlag(Parts.Order) && kind!="StartUp" && t["IsEnable"] is JsonValue)
                values["IsEnable"]=Copy(t["IsEnable"]);
            items.Add(new JsonObject{["id"]=id,["fields"]=values});
        }
        return new JsonObject {["order"]=options.HasFlag(Parts.Order),["items"]=items};
    }
    internal static void Merge(JsonObject target,JsonObject plan)
    {
        var profile=Active(target);
        var a=profile["TaskQueue"]!.AsArray();
        var list=Enumerate(a).ToDictionary(x=>x.Key);
        var ordered=new List<JsonObject>();
        bool order=plan["order"]!.GetValue<bool>();
        int copied=0;
        foreach(var item in plan["items"]!.AsArray().OfType<JsonObject>())
        {
            string id=item["id"]!.GetValue<string>();
            if(!list.TryGetValue(id,out var dest) || ordered.Contains(dest.Task))continue;
            var allowed=Allowed[dest.Kind].Fields.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            foreach(var pair in item["fields"]!.AsObject())
            {
                if(!allowed.Contains(pair.Key) && !(order && pair.Key=="IsEnable" && dest.Kind!="StartUp"))continue;
                if(!dest.Task.ContainsKey(pair.Key) && pair.Key!="WeeklySchedule")continue;
                dest.Task[pair.Key]=Copy(pair.Value);copied++;
            }
            ordered.Add(dest.Task);
        }
        if(copied==0)throw new IOException("两份配置没有可同步的对应项目。");
        if(order)
        {
            int i=0;
            var sequence=a.ToArray();
            a.Clear();
            foreach(var old in sequence)a.Add(old is JsonObject entry && ordered.Contains(entry)?ordered[i++]:old);
            profile["TaskSelectedIndex"]=0;
        }
    }
    public static void Queue(Row source, Row target,Parts parts)
    {
        if(source.S.Key==target.S.Key || !Packages.IsManaged(source.Dir) || !Packages.IsManaged(target.Dir))
            throw new IOException("需要两个不同的 MoreMAA 副本。");
        var plan=PlanFor(JsonNode.Parse(File.ReadAllText(Config(source)))!.AsObject(),parts);
        var dest=JsonNode.Parse(File.ReadAllText(Config(target)))!.AsObject();
        plan["profile"]=Copy(dest["Current"]);
        Merge(dest,plan);
        var path=Plan(target);
        if(File.Exists(path))throw new IOException("该客户端已有待同步设置，请先完成或取消。");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path+".tmp",plan.ToJsonString());
        File.Move(path+".tmp",path);
        target.ChangeNote="待同步 · 退出该 MAA 后生效";
        target.Changed();
    }
    public static void Cancel(Row r)
    {
        File.Delete(Plan(r));r.ChangeNote="";r.Changed();
    }
    public static bool Apply(Row r)
    {
        var file=Plan(r);
        if(!File.Exists(file))return false;
        if(!Packages.IsManaged(r.Dir) || r.Active || Packages.IsRunning(r.Dir))return false;
        var target=Config(r);
        if(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))throw new IOException("拒绝修改配置链接。");
        string current=File.ReadAllText(target);
        var obj=JsonNode.Parse(current)!.AsObject();
        var plan=JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if(plan["profile"]?.ToString()!=obj["Current"]?.ToString())throw new IOException("目标已切换配置，请取消后重新同步。");
        Merge(obj,plan);
        string folder=Path.Combine(Path.GetDirectoryName(file)!,"backups");
        Directory.CreateDirectory(folder);
        string previous=Path.Combine(folder,$"{r.S.Key}-{DateTime.Now:yyyyMMdd-HHmmssfff}.json");
        File.WriteAllText(previous,current);
        var tmp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(tmp,obj.ToJsonString(new JsonSerializerOptions{WriteIndented=true}));
            _=Active(JsonNode.Parse(File.ReadAllText(tmp))!.AsObject());
            if(Packages.IsRunning(r.Dir) || current!=File.ReadAllText(target))throw new IOException("目标配置正在变化，未覆盖。");
            File.Move(tmp,target,true);
            File.Delete(file);
            r.ChangeNote=""; r.Reload(r.Dir);
            return true;
        }
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
}
