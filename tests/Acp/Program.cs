using System.Text;
using System.Text.Json.Nodes;
using V1 = Acpv1.Acpv1Serializer;
using V2 = Acpv2.Acpv2Serializer;

const string prompt = """{"sessionId":"s1","prompt":[{"type":"text","text":"こんにちは","_meta":{"extra":[1,true,null]}}]}""";
const string request = $$$"""{"jsonrpc":"2.0","method":"session/prompt","id":3,"params":{{{prompt}}}}""";
const string update = """{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"ok"}}""";
const string notification = $$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{{{update}}}}}""";
const string error = """{"jsonrpc":"2.0","id":"abc","error":{"code":-32601,"message":"Unknown method"}}""";

foreach (var json in new[] { request, notification, error })
{
    var bytes = Encoding.UTF8.GetBytes(json);
    Check(json, V1.SerializeToUtf8Bytes(V1.Deserialize<Acpv1.Root>(bytes)));
    Check(json, V2.SerializeToUtf8Bytes(V2.Deserialize<Acpv2.Root>(bytes)));
}

foreach (var json in new[]
{
    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""",
    """{"jsonrpc":"2.0","id":2,"result":{"stopReason":"end_turn"}}""",
})
    Check(json, V1.SerializeToUtf8Bytes(V1.Deserialize<Acpv1.Root>(Encoding.UTF8.GetBytes(json))));

foreach (var json in new[]
{
    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":2,"info":{"name":"test","version":"1"}}}""",
    """{"jsonrpc":"2.0","id":2,"result":{"messageId":"m"}}""",
})
    Check(json, V2.SerializeToUtf8Bytes(V2.Deserialize<Acpv2.Root>(Encoding.UTF8.GetBytes(json))));

var input = Encoding.UTF8.GetBytes(prompt);
Check(prompt, V1.SerializeToUtf8Bytes(V1.Deserialize<Acpv1.PromptRequest>(input)));
Check(prompt, V2.SerializeToUtf8Bytes(V2.Deserialize<Acpv2.PromptRequest>(input)));

var chunk = Encoding.UTF8.GetBytes(update);
var first = V1.Deserialize<Acpv1.SessionUpdate>(chunk);
var second = V2.Deserialize<Acpv2.SessionUpdate>(chunk);
if (first.Value is not Acpv1.AgentMessageChunkSessionUpdate || second.Value is not Acpv2.AgentMessageChunkSessionUpdate)
    throw new Exception("Wrong sessionUpdate variant");
Check(update, V1.SerializeToUtf8Bytes(first));
Check(update, V2.SerializeToUtf8Bytes(second));

const string clear = """{"sessionUpdate":"session_info_update","title":null}""";
const string omitted = """{"sessionUpdate":"session_info_update"}""";
foreach (var json in new[] { clear, omitted })
{
    var bytes = Encoding.UTF8.GetBytes(json);
    var a = V1.Deserialize<Acpv1.SessionUpdate>(bytes);
    var b = V2.Deserialize<Acpv2.SessionUpdate>(bytes);
    if (((Acpv1.SessionInfoUpdateSessionUpdate)a.Value!).Title.IsSpecified != (json == clear)
        || ((Acpv2.SessionInfoUpdateSessionUpdate)b.Value!).Title.IsSpecified != (json == clear))
        throw new Exception("Lost title presence");
    Check(json, V1.SerializeToUtf8Bytes(a));
    Check(json, V2.SerializeToUtf8Bytes(b));
}

var clearTitle = new Acpv2.SessionInfoUpdateSessionUpdate { SessionUpdate = "session_info_update", Title = null };
if (!clearTitle.Title.IsSpecified || clearTitle.Title.Value != null)
    throw new Exception("Explicit null must be specified");
Check(clear, V2.SerializeToUtf8Bytes(clearTitle));
var rename = new Acpv2.SessionInfoUpdateSessionUpdate { SessionUpdate = "session_info_update", Title = "new" };
Check("""{"sessionUpdate":"session_info_update","title":"new"}""", V2.SerializeToUtf8Bytes(rename));

const string extension = """{"type":"_custom","payload":{"items":[1,null,false]}}""";
Check(extension, V2.SerializeToUtf8Bytes(V2.Deserialize<Acpv2.ContentBlock>(Encoding.UTF8.GetBytes(extension))));

Console.WriteLine("ACP v1 and v2 round trips passed.");

static void Check(string json, byte[] actual)
{
    if (!JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(actual)))
        throw new Exception($"Expected {json}, got {Encoding.UTF8.GetString(actual)}");
}
