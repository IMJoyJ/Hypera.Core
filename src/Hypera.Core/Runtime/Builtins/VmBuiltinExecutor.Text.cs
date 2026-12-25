using System.Text.Json.Nodes;
using Hypera.Compiler;

namespace Hypera.Runtime;

internal static partial class VmBuiltinExecutor
{
    private static long EvalTextInt(EmueraEngine engine, BuiltinMethodKind kind, CallWindow w) => kind switch
    {
        BuiltinMethodKind.HPR_JSON_GET => engine.Texts.GetNumber(w.GetStr(0), w.GetStr(1), w.GetInt(2)),
        BuiltinMethodKind.HPR_JSON_TYPE => engine.Texts.GetKind(w.GetStr(0), w.GetStr(1)),
        _ => engine.Texts.Count(w.GetStr(0), w.GetStr(1)),
    };

    private static string EvalTextStr(EmueraEngine engine, BuiltinMethodKind kind, CallWindow w) => kind switch
    {
        BuiltinMethodKind.HPR_JSON_GETS => engine.Texts.GetText(w.GetStr(0), w.GetStr(1), w.GetStr(2)),
        BuiltinMethodKind.HPR_JSON_KEY => engine.Texts.GetKey(w.GetStr(0), w.GetStr(1), w.GetInt(2)),
        BuiltinMethodKind.HPR_JSON_SET => TextLibrary.Set(
            w.GetStr(0), w.GetStr(1), w.GetTag(2) == CallArgTag.Str ? JsonValue.Create(w.GetStr(2)) : JsonValue.Create(w.GetInt(2))),
        BuiltinMethodKind.HPR_JSON_PUT => TextLibrary.Set(w.GetStr(0), w.GetStr(1), TextLibrary.ParseToChange(w.GetStr(2))),
        BuiltinMethodKind.HPR_JSON_REMOVE => TextLibrary.Remove(w.GetStr(0), w.GetStr(1)),
        BuiltinMethodKind.HPR_BASE64 => TextLibrary.ToBase64(w.GetStr(0), w.GetStr(1, "base64")),
        BuiltinMethodKind.HPR_UNBASE64 => TextLibrary.FromBase64(w.GetStr(0)),
        BuiltinMethodKind.HPR_URLENCODE => Uri.EscapeDataString(w.GetStr(0)),
        BuiltinMethodKind.HPR_URLDECODE => Uri.UnescapeDataString(w.GetStr(0)),
        BuiltinMethodKind.HPR_HASH => TextLibrary.Hash(w.GetStr(0), w.GetStr(1), w.GetStr(2, "hex")),
        _ => TextLibrary.Hmac(w.GetStr(0), w.GetStr(1), w.GetStr(2), w.GetStr(3, "hex")),
    };
}
