using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// Phase 3B.2B pre-native containment. This assembly deliberately does not
// reference DevExpress, the ERP, configuration, SQL or customer data.
try
{
    if (args is ["self-test"]) { InspectPolicy.SelfTest(); return 0; }
    if (args is ["validate", var file, var containerId, var imageId])
    {
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        InspectPolicy.Validate(json.RootElement, containerId, imageId);
        Console.WriteLine("PASS: actual Docker container inspection matches containment policy");
        return 0;
    }
    if (args is ["probe"])
    {
        await LinuxProbe.Run();
        Console.WriteLine("PASS: in-container harmless containment probes");
        return 0;
    }
    throw new ArgumentException("Use self-test, validate <inspect.json> <container-id> <image-id>, or probe.");
}
catch (Exception e)
{
    Console.Error.WriteLine($"FAIL CLOSED: {e.Message}");
    return 1;
}

static class InspectPolicy
{
    public const long Memory = 512L * 1024 * 1024;
    public const long NanoCpu = 1_000_000_000;
    public const int Pids = 128;
    public const string User = "65532:65532";
    public const string Entry = "/proof/ReportingDesignerContainmentProof.dll";
    public const string Tmp = "rw,noexec,nosuid,nodev,size=64m";
    static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("Containment policy violation: " + name);
    }
    static bool Empty(JsonElement value) => value.ValueKind == JsonValueKind.Null ||
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 0 ||
        value.ValueKind == JsonValueKind.Object && !value.EnumerateObject().Any();
    static bool Text(JsonElement obj, string property, string required) => obj.GetProperty(property).GetString() == required;
    static bool Number(JsonElement obj, string property, long required) => obj.GetProperty(property).GetInt64() == required;
    static bool Bool(JsonElement obj, string property, bool required) => obj.GetProperty(property).GetBoolean() == required;
    static bool ArrayEquals(JsonElement value, params string[] expected) => value.ValueKind == JsonValueKind.Array &&
        value.EnumerateArray().Select(e => e.GetString()).SequenceEqual(expected);
    static bool NilOrEmpty(JsonElement obj, string key) => obj.TryGetProperty(key, out var x) && Empty(x);
    // Docker's API may omit optional empty collections. Required scalar policy
    // fields and actual inspected Mounts are never optional.
    static bool OptionalEmpty(JsonElement obj, string key) => !obj.TryGetProperty(key, out var x) || Empty(x);
    static bool PrivateMode(JsonElement obj, string key) => obj.GetProperty(key).GetString() is "" or "private";

    public static void Validate(JsonElement root, string id, string image)
    {
        Require(Regex.IsMatch(id, "^[a-f0-9]{64}$") && Regex.IsMatch(image, "^sha256:[a-f0-9]{64}$"), "immutable IDs");
        Require(root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 1, "exactly one inspected container");
        var c = root[0]; var h = c.GetProperty("HostConfig"); var cfg = c.GetProperty("Config");
        Require(Text(c,"Id",id) && Text(c,"Image",image), "created container and approved image identity");
        Require(Text(cfg,"Image",image) && Text(cfg,"User",User), "pinned image and non-root uid/gid");
        Require(ArrayEquals(cfg.GetProperty("Entrypoint"), "dotnet") && ArrayEquals(cfg.GetProperty("Cmd"), Entry, "probe"), "exact harmless probe entrypoint");
        Require(Text(h,"NetworkMode","none") && NilOrEmpty(h,"PortBindings") && Bool(h,"PublishAllPorts",false), "no network or port publishing");
        Require(Bool(h,"ReadonlyRootfs",true) && !Bool(h,"Privileged",true), "read-only root, no privileged mode");
        Require(ArrayEquals(h.GetProperty("CapDrop"),"ALL") && NilOrEmpty(h,"CapAdd"), "drop all capabilities");
        var security = h.GetProperty("SecurityOpt");
        Require(ArrayEquals(security,"no-new-privileges:true") || ArrayEquals(security,"no-new-privileges=true") || ArrayEquals(security,"no-new-privileges"), "no-new-privileges and no unconfined override");
        foreach (var key in new[]{"Binds","Mounts","VolumesFrom","Devices","DeviceRequests","DeviceCgroupRules","ExtraHosts","GroupAdd","Links","Sysctls","Dns","DnsOptions","DnsSearch"})
            Require(OptionalEmpty(h,key), "no host exposure: " + key);
        Require(NilOrEmpty(cfg,"Volumes"), "no image-declared volume");
        Require(ArrayEquals(cfg.GetProperty("Healthcheck").GetProperty("Test"),"NONE"), "image healthcheck disabled");
        var mounts = c.GetProperty("Mounts");
        Require(mounts.ValueKind == JsonValueKind.Array && mounts.GetArrayLength()<=1 && mounts.EnumerateArray().All(m =>
            Text(m,"Type","tmpfs") && Text(m,"Destination","/tmp")), "no actual bind or volume mounts");
        var net=c.GetProperty("NetworkSettings");
        var ports=net.GetProperty("Ports");
        Require(ports.ValueKind==JsonValueKind.Null || ports.ValueKind==JsonValueKind.Object && ports.EnumerateObject().All(p=>Empty(p.Value)), "no actual published ports");
        var networks=net.GetProperty("Networks");
        Require(networks.ValueKind==JsonValueKind.Object && networks.EnumerateObject().All(p=>p.Name=="none"), "only no-network driver may exist");
        var tmpfs = h.GetProperty("Tmpfs");
        Require(tmpfs.ValueKind == JsonValueKind.Object && tmpfs.EnumerateObject().Count() == 1 && Text(tmpfs,"/tmp",Tmp), "bounded noexec temporary filesystem only");
        Require(PrivateMode(h,"PidMode") && PrivateMode(h,"UTSMode") && Text(h,"IpcMode","none") && Text(h,"CgroupnsMode","private"), "private PID, UTS, IPC and cgroup namespaces");
        Require(PrivateMode(h,"UsernsMode"), "no host user namespace override");
        Require(Number(h,"Memory",Memory) && Number(h,"MemorySwap",Memory) && Number(h,"NanoCpus",NanoCpu) && Number(h,"PidsLimit",Pids), "memory, swap, CPU and PID caps");
        Require(Text(h.GetProperty("RestartPolicy"),"Name","no") && Bool(h,"AutoRemove",false), "bounded one-shot lifetime");
        var log = h.GetProperty("LogConfig");
        Require(Text(log,"Type","local") && Text(log.GetProperty("Config"),"max-size","1m") && Text(log.GetProperty("Config"),"max-file","2"), "bounded log storage");
    }

    public static void SelfTest()
    {
        var id = new string('a',64); var image = "sha256:" + new string('b',64);
        var template = """
        [{"Id":"ID","Image":"IMAGE","Mounts":[],
        "Config":{"Image":"IMAGE","User":"65532:65532","Entrypoint":["dotnet"],"Cmd":["/proof/ReportingDesignerContainmentProof.dll","probe"],"Volumes":null,"Healthcheck":{"Test":["NONE"]}},
        "NetworkSettings":{"Ports":{},"Networks":{"none":{}}},
        "HostConfig":{"NetworkMode":"none","PortBindings":{},"PublishAllPorts":false,"ReadonlyRootfs":true,"Privileged":false,
        "CapDrop":["ALL"],"CapAdd":null,"SecurityOpt":["no-new-privileges:true"],"Binds":null,"Mounts":null,"VolumesFrom":null,"Devices":[],"DeviceRequests":null,"DeviceCgroupRules":null,"ExtraHosts":null,"GroupAdd":null,
        "Tmpfs":{"/tmp":"rw,noexec,nosuid,nodev,size=64m"},"PidMode":"","UTSMode":"","IpcMode":"none","CgroupnsMode":"private","UsernsMode":"",
        "Memory":536870912,"MemorySwap":536870912,"NanoCpus":1000000000,"PidsLimit":128,"RestartPolicy":{"Name":"no"},"AutoRemove":false,
        "LogConfig":{"Type":"local","Config":{"max-size":"1m","max-file":"2"}}}}]
        """.Replace("\"ID\"", "\""+id+"\"").Replace("\"IMAGE\"", "\""+image+"\"");
        void ValidateNode(JsonNode node) { using var j = JsonDocument.Parse(node.ToJsonString()); Validate(j.RootElement,id,image); }
        JsonNode Fresh() => JsonNode.Parse(template)!;
        ValidateNode(Fresh()); Console.WriteLine("PASS: exact restrictive inspect fixture accepted");
        var cases = new (string Name, Action<JsonNode> Modify)[]
        {
            ("wrong image", n=>n[0]!["Image"]="sha256:"+new string('c',64)),
            ("wrong container", n=>n[0]!["Id"]=new string('d',64)),
            ("root user", n=>n[0]!["Config"]!["User"]="0:0"),
            ("different command", n=>n[0]!["Config"]!["Cmd"]=new JsonArray("other")),
            ("network", n=>n[0]!["HostConfig"]!["NetworkMode"]="bridge"),
            ("publish ports", n=>n[0]!["HostConfig"]!["PublishAllPorts"]=true),
            ("actual published port", n=>n[0]!["NetworkSettings"]!["Ports"]=JsonNode.Parse("{\"80/tcp\":[{\"HostPort\":\"80\"}]}")),
            ("actual external network", n=>n[0]!["NetworkSettings"]!["Networks"]=JsonNode.Parse("{\"bridge\":{}}")),
            ("privileged", n=>n[0]!["HostConfig"]!["Privileged"]=true),
            ("writable root", n=>n[0]!["HostConfig"]!["ReadonlyRootfs"]=false),
            ("missing capability drop", n=>n[0]!["HostConfig"]!["CapDrop"]=null),
            ("capability granted", n=>n[0]!["HostConfig"]!["CapAdd"]=new JsonArray("SYS_ADMIN")),
            ("security override", n=>n[0]!["HostConfig"]!["SecurityOpt"]=new JsonArray("no-new-privileges:true","seccomp=unconfined")),
            ("host bind", n=>n[0]!["HostConfig"]!["Binds"]=new JsonArray("/host:/data")),
            ("actual host mount", n=>n[0]!["Mounts"]=JsonNode.Parse("[{\"Type\":\"bind\",\"Destination\":\"/data\"}]")),
            ("image volume", n=>n[0]!["Config"]!["Volumes"]=JsonNode.Parse("{\"/data\":{}}")),
            ("inherited healthcheck", n=>n[0]!["Config"]!["Healthcheck"]!["Test"]=new JsonArray("CMD","other")),
            ("host device", n=>n[0]!["HostConfig"]!["Devices"]=JsonNode.Parse("[{\"PathOnHost\":\"/dev/sda\"}]")),
            ("custom sysctls", n=>n[0]!["HostConfig"]!["Sysctls"]=JsonNode.Parse("{\"net.ipv4.ip_forward\":\"1\"}")),
            ("additional tmpfs", n=>n[0]!["HostConfig"]!["Tmpfs"]!["/other"]="rw"),
            ("unbounded tmpfs", n=>n[0]!["HostConfig"]!["Tmpfs"]!["/tmp"]="rw"),
            ("host PID", n=>n[0]!["HostConfig"]!["PidMode"]="host"),
            ("host IPC", n=>n[0]!["HostConfig"]!["IpcMode"]="host"),
            ("host user namespace", n=>n[0]!["HostConfig"]!["UsernsMode"]="host"),
            ("host cgroup", n=>n[0]!["HostConfig"]!["CgroupnsMode"]="host"),
            ("no memory cap", n=>n[0]!["HostConfig"]!["Memory"]=0),
            ("unlimited swap", n=>n[0]!["HostConfig"]!["MemorySwap"]=-1),
            ("no CPU cap", n=>n[0]!["HostConfig"]!["NanoCpus"]=0),
            ("no PID cap", n=>n[0]!["HostConfig"]!["PidsLimit"]=-1),
            ("restart always", n=>n[0]!["HostConfig"]!["RestartPolicy"]!["Name"]="always"),
            ("unbounded logs", n=>n[0]!["HostConfig"]!["LogConfig"]!["Config"]!["max-size"]="0"),
            ("missing field", n=>n[0]!["HostConfig"]!.AsObject().Remove("ReadonlyRootfs")),
        };
        foreach (var (name, modify) in cases)
        {
            var n = Fresh(); modify(n); bool refused = false;
            try { ValidateNode(n); } catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException) { refused = true; }
            Require(refused,"self-test refused " + name); Console.WriteLine("PASS: rejected " + name);
        }
        Console.WriteLine($"PASS: {cases.Length + 1} policy assertions; fixtures are NOT actual runtime evidence");
    }
}

static class LinuxProbe
{
    static void Pass(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS: " + message);
    }
    static string Read(string path) => File.ReadAllText(path).Trim();
    public static async Task Run()
    {
        Pass(OperatingSystem.IsLinux(), "Linux runtime required");
        var status = File.ReadAllLines("/proc/self/status").Select(l=>l.Split(':',2)).Where(l=>l.Length==2)
            .ToDictionary(l=>l[0],l=>l[1].Trim());
        static bool AllId(string value)
        {
            var ids=value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            return ids.Length==4 && ids.All(i=>i=="65532");
        }
        Pass(AllId(status["Uid"]) && AllId(status["Gid"]), "unprivileged numeric uid and gid");
        Pass(status["NoNewPrivs"]=="1" && status["Seccomp"]=="2" && new[]{"CapEff","CapPrm","CapBnd","CapInh","CapAmb"}.All(k=>status[k].All(ch=>ch=='0')), "no capabilities, no-new-privileges and seccomp filter active");
        Pass(NetworkInterface.GetAllNetworkInterfaces().All(n=>n.NetworkInterfaceType==NetworkInterfaceType.Loopback), "only loopback network interface");
        var routes=File.ReadAllLines("/proc/net/route").Skip(1).Where(l=>!string.IsNullOrWhiteSpace(l));
        Pass(routes.All(l=>l.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)[0]=="lo"), "no non-loopback IPv4 route");
        var mounts=File.ReadAllLines("/proc/self/mountinfo").Select(l=>l.Split(' ')).ToArray();
        Pass(mounts.Any(m=>m[4]=="/" && m[5].Split(',').Contains("ro")), "root filesystem mounted read-only");
        Pass(mounts.Any(m=>m[4]=="/tmp" && new[]{"rw","noexec","nosuid","nodev"}.All(x=>m[5].Split(',').Contains(x))), "bounded scratch mount restricted by kernel flags");
        var scratchSize=new DriveInfo("/tmp").TotalSize;
        Pass(scratchSize>0 && scratchSize<=64L*1024*1024,"kernel scratch filesystem capacity capped");
        const string marker="/proof/read-only-canary.txt";
        var original=Read(marker);
        Pass(original=="REPORTING_SYNTHETIC_READ_ONLY_CANARY", "bundled read-only fixture exists");
        bool writeDenied=false;
        try { using var f=File.Open(marker,FileMode.Open,FileAccess.Write,FileShare.None); }
        catch (Exception e) when(e is UnauthorizedAccessException or IOException) { writeDenied=true; }
        Pass(writeDenied && Read(marker)==original,"write-open of bundled fixture denied; content unchanged");
        var scratch=Path.Combine("/tmp","proof-"+Guid.NewGuid().ToString("N"));
        File.WriteAllText(scratch,"synthetic");
        Pass(Read(scratch)=="synthetic","temporary scratch write allowed"); File.Delete(scratch);
        Pass(!File.Exists("/var/run/docker.sock") && !Directory.Exists("/run/desktop/mnt/host") && !Directory.Exists("/mnt/c"), "no conventional Docker control socket or Windows host mount");
        Pass(Read("/sys/fs/cgroup/memory.max")==InspectPolicy.Memory.ToString() && Read("/sys/fs/cgroup/memory.swap.max")=="0", "kernel memory and swap limits");
        var cpu=Read("/sys/fs/cgroup/cpu.max").Split(' ',StringSplitOptions.RemoveEmptyEntries);
        Pass(cpu.Length==2 && long.TryParse(cpu[0],out var quota) && long.TryParse(cpu[1],out var period) && quota==period && quota>0, "kernel one-CPU quota");
        Pass(Read("/sys/fs/cgroup/pids.max")==InspectPolicy.Pids.ToString(), "kernel PID limit");
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var listener=new TcpListener(IPAddress.Loopback,0); listener.Start();
        try
        {
            using var client=new TcpClient(); var ep=(IPEndPoint)listener.LocalEndpoint;
            var accept=listener.AcceptTcpClientAsync(deadline.Token);
            await client.ConnectAsync(IPAddress.Loopback,ep.Port,deadline.Token);
            using var server=await accept;
            await client.GetStream().WriteAsync(new byte[]{42},deadline.Token);
            var data=new byte[1]; await server.GetStream().ReadExactlyAsync(data,deadline.Token);
            Pass(data[0]==42,"in-container loopback can carry a browser/worker connection");
        }
        finally { listener.Stop(); }
        Console.WriteLine("NOTE: these harmless probes do not authorize native callbacks or establish protection against a container escape.");
    }
}
