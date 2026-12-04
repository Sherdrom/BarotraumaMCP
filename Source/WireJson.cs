using System.Reflection;

namespace BarotraumaMCP;

internal static class WireJson
{
    // .NET 8 caches reflection accessors process-wide. Only pass BCL types to the serializer
    // so its cached metadata cannot keep a plugin assembly alive after unload.
    internal static object? Value(object? value)
    {
        if (value is Array array) return array.Cast<object?>().Select(Value).ToArray();
        if (value is IDictionary<string, object?> map) return map.ToDictionary(p => p.Key, p => Value(p.Value));
        if (value == null || value.GetType().Assembly != typeof(WireJson).Assembly) return value;
        return value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .ToDictionary(p => p.Name, p => Value(p.GetValue(value)));
    }
}
