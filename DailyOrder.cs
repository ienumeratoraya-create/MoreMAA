using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MoreMAA;

// A backup describes a permutation, never a set of task parameters. The position
// recorded for repeated tasks is their position *after* the last successful apply.
internal sealed record TaskMark(string Kind,string Name,string Fingerprint,int Original);
internal sealed record OrderMap(string Profile, TaskMark[] Entries);
internal sealed record OrderEdit(byte[] Before,byte[] After,OrderMap Original)
{
    public bool Changed=>!Before.SequenceEqual(After);
}
internal static class DailyOrder
{
    static readonly string[] Official={"StartUp","Infrast","Fight","Recruit","Mall","Award","UserDataUpdate"};
    static readonly string[] Bili={"StartUp","Fight","Recruit","Mall","Infrast","Award","UserDataUpdate"};

    public static string FileFor(Row row)
    {
        if(!Packages.IsManaged(row.Dir))throw new IOException($"{row.SlotName} 不是有效的受管副本。");
        string path=Path.Combine(row.Dir,"config","gui.new.json");
        if(!File.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"{row.SlotName} 配置丢失或是文件链接。");
        return path;
    }

    public static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
    static InvalidDataException Bad()=>new("无法识别 MAA 任务列表，未改动配置。");
    static string Field(JsonObject o,string name)=>o[name]?.GetValue<string>()??throw Bad();

    // Prefer the unchanged task, then its user-defined name, finally stable
    // occurrence order. Never exchange a task with a different type.
    static int[] MapOriginal(OrderMap? previous,TaskMark[] current)
    {
        var result=Enumerable.Range(0,current.Length).ToArray();
        if(previous==null)return result;
        var old=previous.Entries;
        if(old.Length!=current.Length || !old.Select(x=>x.Original).Order().SequenceEqual(result))
            throw new InvalidDataException("任务增删后无法可靠匹配原顺序，请先核对任务列表。");
        var unused=new SortedSet<int>(result);
        Array.Fill(result,-1);
        for(int pass=0;pass<3;pass++)
        for(int i=0;i<current.Length;i++)
        {
            if(result[i]!=-1)continue;
            var t=current[i];
            int pos=unused.FirstOrDefault(j=>old[j].Kind==t.Kind && (pass switch{
                0=>old[j].Fingerprint==t.Fingerprint,
                1=>t.Name!="" && t.Name==old[j].Name,
                _=>true
            }),-1);
            if(pos<0)continue;
            result[i]=old[pos].Original;
            unused.Remove(pos);
        }
        if(unused.Count!=0)throw new InvalidDataException("任务类型已变更，无法安全匹配原顺序。");
        return result;
    }

    public static OrderEdit Make(byte[] input,string client,OrderMap? previous,bool restore)
    {
        var root=JsonNode.Parse(Encoding.UTF8.GetString(input).TrimStart('\uFEFF'))?.AsObject()??throw Bad();
        var profile=Field(root,"Current");
        if(root["ConfigVersion"]?.GetValue<int>()!=1 || root["Configurations"]?[profile] is not JsonObject config ||
           config["TaskQueue"] is not JsonArray tasks || tasks.Count==0)throw Bad();
        if(config["Gui"]?["RuntimeSettings"]?["ClientType"]?.GetValue<string>()!=client)
            throw new InvalidDataException("MAA 的客户端类型与绑定不一致，先检查官服和 B 服。");
        if(previous!=null && previous.Profile!=profile)
            throw new InvalidDataException("配置方案已切换，请先切回保存原顺序时使用的配置。");
        if(restore && previous==null)throw new InvalidDataException("没有可恢复的原顺序。");
        var rule=client switch{"Official"=>Official,"Bilibili"=>Bili,_=>throw Bad()};
        var entries=tasks.Select(x=>x as JsonObject??throw Bad()).ToArray();
        var marks=entries.Select((t,i)=>new TaskMark(Field(t,"TaskType"),t["Name"]?.GetValue<string>()??"",
            Hash(JsonSerializer.SerializeToUtf8Bytes(t)),i)).ToArray();
        var original=MapOriginal(previous,marks);
        var indices=Enumerable.Range(0,entries.Length).ToArray();
        if(restore)
            indices=indices.OrderBy(i=>original[i]).ToArray();
        else
        {
            var seats=indices.Where(i=>rule.Contains(marks[i].Kind) && entries[i]["IsEnable"]?.GetValue<bool>()==true).ToArray();
            var sorted=seats.OrderBy(i=>Array.IndexOf(rule,marks[i].Kind)).ToArray();
            for(int i=0;i<seats.Length;i++)indices[seats[i]]=sorted[i];
        }
        var map=new OrderMap(profile,indices.Select(i=>marks[i] with{Original=original[i]}).ToArray());
        if(indices.Select((v,i)=>v==i).All(v=>v))return new(input,input,map);
        if(config["TaskSelectedIndex"] is JsonValue index && index.TryGetValue<int>(out var selected) &&
           selected>=0 && selected<indices.Length) config["TaskSelectedIndex"]=Array.IndexOf(indices,selected);
        tasks.Clear();
        foreach(int i in indices)tasks.Add(entries[i]);
        var output=JsonSerializer.SerializeToUtf8Bytes(root,new JsonSerializerOptions{WriteIndented=true});
        return new(input,output,map);
    }

    public static OrderEdit Prepare(Row row,OrderMap? previous,bool restore)=>
        Make(File.ReadAllBytes(FileFor(row)),row.S.Client,previous,restore);
}
