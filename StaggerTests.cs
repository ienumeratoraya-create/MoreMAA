#if DEBUG
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;

namespace MoreMAA;

// Local tests use synthetic profiles, deterministic clocks and fake process
// handles. No game process or user configuration is ever opened for writing.
internal static class StaggerTests
{
    sealed class Client : IStaggerHost
    {
        public int[] Ids={0,0},Close={0,0},Open={0,0};
        public bool[] Ready={true,true}, Refuse={false,false};
        int N(Row r)=>r.Official?0:1;
        public int ProcessId(Row r)=>Ids[N(r)];
        public bool Connected(Row r)=>Ready[N(r)] && ProcessId(r)>0;
        public bool RequestExit(Row r,int pid)
        {
            int n=N(r);Close[n]++;
            if(Refuse[n])return false;
            Ids[n]=0;return true;
        }
        public void Reopen(Row r){int n=N(r);Open[n]++;Ready[n]=false;Ids[n]=500+n;}
    }
    static void Check(bool value,string error){if(!value)throw new Exception(error);}
    static JsonObject Active(JsonObject j)=>j["Configurations"]!["current"]!.AsObject();
    static JsonArray Queue(JsonObject j)=>Active(j)["TaskQueue"]!.AsArray();
    static JsonObject Read(Row row)=>JsonNode.Parse(File.ReadAllText(DailyOrder.FileFor(row)))!.AsObject();
    static string Sequ(JsonObject j)=>string.Join(",",Queue(j).OfType<JsonObject>()
        .Where(t=>t["IsEnable"]!.GetValue<bool>()).Select(t=>t["TaskType"]!.ToString()));
    static string Values(JsonObject j)=>string.Join("|",Queue(j).Select(x=>x!.ToJsonString()).Order());
    static string Selected(JsonObject j)=>Queue(j)[Active(j)["TaskSelectedIndex"]!.GetValue<int>()]!["Tag"]!.ToString();
    static JsonObject Make(string type)
    {
        var list=new JsonArray();
        foreach(var k in new[]{"StartUp","Fight","Fight","Fight","Infrast","Recruit","Mall","Roguelike","UserDataUpdate","SwitchTheme","Award"})
        {
            int i=list.Count;
            list.Add(new JsonObject{["TaskType"]=k,["$type"]=k+"Task",["Name"]=i==3?"第三条":"",
                ["Tag"]=i,["IsEnable"]=i is not(1 or 3 or 7 or 9),["UseMedicine"]=type=="Official",["Param"]=i+4});
        }
        var main=new JsonObject{["TaskQueue"]=list,["TaskSelectedIndex"]=4,
            ["Gui"]=new JsonObject{["RuntimeSettings"]=new JsonObject{["ClientType"]=type}}};
        return new JsonObject{["ConfigVersion"]=1,["Current"]="current",
            ["Configurations"]=new JsonObject{["current"]=main,["other"]=new JsonObject{["marker"]="keep"}}};
    }
    public static void Run(Action<string> log)
    {
        var root=Path.Combine(AppContext.BaseDirectory,"order-qa-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var device=new Device(0,"test","",true);
            Row Create(string client)
            {
                var r=new Row(new Slot{Client=client,Index=0,Created=53},device,root);
                Directory.CreateDirectory(Path.Combine(r.Dir,"config"));
                File.WriteAllText(Path.Combine(r.Dir,"config",".maadesk-instance"),"MaaDesk/1:"+Path.GetFileName(r.Dir));
                File.WriteAllText(Path.Combine(r.Dir,"config","gui.new.json"),Make(client).ToJsonString());
                return r;
            }
            Row a=Create("Official"),b=Create("Bilibili");
            Row[] pair={b,a};
            var host=new Client();
            var service=new Stagger(root,host);
            var clock=DateTime.UtcNow;
            void Step(int seconds=1){clock=clock.AddSeconds(seconds);service.Advance(pair,clock);}
            string Initial()=>Read(a).ToJsonString()+Read(b).ToJsonString();
            var original=Initial();
            var ordered=Stagger.Pairs(pair).Single();
            var before=ordered.Select(Read).ToArray();
            service.RequestChange(pair,false);Step();
            Check(!service.Pending && service.HasBackup(ordered) && host.Open.Sum()==0,"offline apply");
            Check(Sequ(Read(a))=="StartUp,Infrast,Fight,Recruit,Mall,Award,UserDataUpdate","official sequence");
            Check(Sequ(Read(b))=="StartUp,Fight,Recruit,Mall,Infrast,Award,UserDataUpdate","bili sequence");
            for(int i=0;i<2;i++)
            {
                var after=Read(ordered[i]);
                Check(Values(after)==Values(before[i])&&Selected(after)==Selected(before[i]),"parameters/selection");
                Check(after["Configurations"]!["other"]!["marker"]!.ToString()=="keep","other profile changed");
                foreach(int n in new[]{1,3,7,9})Check(Queue(after)[n]!["Tag"]!.GetValue<int>()==n,"inactive task moved");
            }
            var stable=Initial();service.RequestChange(pair,false);
            Check(!service.Pending && Initial()==stable,"idempotent apply");
            var current=Read(a);
            var fight=Queue(current).OfType<JsonObject>().Single(t=>t["Tag"]!.GetValue<int>()==2);
            fight["Param"]=105;fight["IsEnable"]=false;fight["UseMedicine"]=false;
            File.WriteAllText(DailyOrder.FileFor(a),current.ToJsonString());
            service=new Stagger(root,host);
            service.RequestChange(pair,true);Step();
            var restored=Read(a);
            Check(Selected(restored)=="4" && Values(restored)==Values(current) && Queue(restored)[2]!["Param"]!.GetValue<int>()==105,"restore later edits");
            Check(Queue(restored).Select(t=>t!["Tag"]!.GetValue<int>()).SequenceEqual(Enumerable.Range(0,11)),"duplicate restore failed");
            File.WriteAllText(DailyOrder.FileFor(a),before[0].ToJsonString());
            Check(Initial()==original,"round trip");
            log("PASS both closed / role order / disabled+duplicate tasks / restore edited settings");

            host.Ids[1]=21;host.Ready[1]=true;
            b.Busy=true;
            service.RequestChange(pair,false);Step();Step(7);
            Check(host.Close.Sum()==0 && Initial()==original,"closed mid-run");
            b.Busy=false;
            Step();Step(3);Step();
            Check(host.Close.SequenceEqual(new[]{0,1}) && host.Open.SequenceEqual(new[]{0,1}),"incorrect reopen set");
            Check(service.Pending && service.Reopening,"missing reconnect check");
            host.Ready[1]=true; Step();
            Check(!service.Pending && Initial()==stable,"reconnected");
            log("PASS busy wait / one client reopened / no duplicate launch / reconnect confirmed");

            host.Ids=new[]{120,121};host.Refuse[1]=true;
            service.RequestChange(pair,true);Step();Step(3);Step(10);
            Check(service.Pending && Initial()==stable && service.Status.Contains("B 服") && host.Close[1]==2,"tray refusal");
            Step(14);Check(host.Close[1]==2,"repeated close");
            service=new Stagger(root,host);
            Step();Step(4);
            Check(host.Close[1]==2 && Initial()==stable,"close repeated across restart");
            host.Ids[1]=0;Step();
            Check(Initial()==original && host.Open.SequenceEqual(new[]{1,2}),"deferred re-open after manager restart");
            host.Ready[0]=host.Ready[1]=true;
            Step();Check(!service.Pending,"lost completion");
            log("PASS tray / persistence / both profiles unchanged while waiting / auto resume");

            host.Ids=new[]{0,0};
            service.BeforeReplace=i=>{if(i==1)throw new IOException("simulated second file failure");};
            service.RequestChange(pair,false);Step();
            Check(!service.Pending && Initial()==original && !service.HasBackup(ordered),"rollback");
            service.BeforeReplace=i=>{if(i==1){host.Ids[0]=888;throw new IOException("interrupted during second write");}};
            service.RequestChange(pair,false);Step();
            Check(service.Writing,"journal not retained");
            service=new Stagger(root,host);
            host.Ids[0]=0;Step();
            Check(!service.Pending && Initial()==original,"restart rollback");
            log("PASS failed second write / interruption / conditional rollback after restart");

            service.RequestChange(pair,false);Step();
            var manual=Read(b);
            var arr=Queue(manual);var entry=arr[6];arr.RemoveAt(6);arr.Insert(4,entry);
            File.WriteAllText(DailyOrder.FileFor(b),manual.ToJsonString());
            Step();Check(Sequ(Read(b))==Sequ(manual),"manual edit overwritten");
            service.RequestChange(pair,false);Step();
            Check(Sequ(Read(b))=="StartUp,Fight,Recruit,Mall,Infrast,Award,UserDataUpdate","reapply lost");
            service.RequestChange(pair,true);Step();
            Check(Queue(Read(b)).Select(t=>t!["Tag"]!.GetValue<int>()).SequenceEqual(Enumerable.Range(0,11)),"first backup replaced");
            host.Ids[0]=33;a.Busy=true;service.RequestChange(pair,false);Step();service.Cancel(pair);
            Check(!service.Pending && host.Ids[0]==33,"cancel");
            log("PASS preserves manual changes / reapply / original retained / cancel");
            var paths=new[]{"MOREMAA_QA_OFFICIAL","MOREMAA_QA_BILI"};
            foreach(var (env,n) in paths.Select((s,i)=>(s,i)))
            {
                var path=Environment.GetEnvironmentVariable(env);
                if(string.IsNullOrEmpty(path))continue;
                var raw=File.ReadAllBytes(path);
                var edit=DailyOrder.Make(raw,ordered[n].S.Client,null,false);
                var reverse=DailyOrder.Make(edit.After,ordered[n].S.Client,edit.Original,true);
                var origin=JsonNode.Parse(Encoding.UTF8.GetString(raw).TrimStart('\uFEFF'))!;
                Check(origin.ToJsonString()==JsonNode.Parse(reverse.After)!.ToJsonString(),"profile round trip");
                string summary(string client,byte[] bytes)
                {
                    var data=JsonNode.Parse(bytes)!;
                    var seq=data["Configurations"]![data["Current"]!.ToString()]!["TaskQueue"]!.AsArray();
                    return client+" "+string.Join(",",seq.OfType<JsonObject>().Where(t=>t["IsEnable"]!.GetValue<bool>()).Select(t=>t["TaskType"]!.ToString()));
                }
                log("PASS read-only profile round trip "+summary(ordered[n].S.Client,edit.After));
            }
        }
        finally
        {
            if(Path.GetDirectoryName(root)==Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)
                && Path.GetFileName(root).StartsWith("order-qa-"))Directory.Delete(root,true);
        }
    }
}
#endif
