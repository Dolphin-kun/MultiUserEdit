using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Reflection;

namespace MultiUserEdit.Commons
{
    internal static class ItemJsonSanitizer
    {
        internal const string TypeProperty = "$type";

        private static readonly ConcurrentDictionary<string, Type?> typeCache = new(StringComparer.Ordinal);

        private static readonly ConcurrentDictionary<(Type Owner, string Property), Type?> enumCache = new();

        public static string RemoveUnknownEnumValues(string itemJson)
        {
            try
            {
                return JToken.Parse(itemJson) is JContainer root && RemoveUnknownEnumValues(root)
                    ? root.ToString(Newtonsoft.Json.Formatting.None)
                    : itemJson;
            }
            catch
            {
                return itemJson;
            }
        }

        public static bool RemoveUnknownEnumValues(JContainer root)
        {
            var removed = root.DescendantsAndSelf()
                .OfType<JProperty>()
                .Where(IsUnknownEnumValue)
                .ToList();

            foreach (var property in removed) property.Remove();

            return removed.Count > 0;
        }

        private static bool IsUnknownEnumValue(JProperty property)
        {
            if (property.Value.Type != JTokenType.Integer) return false;
            if (property.Parent is not JObject owner) return false;

            if ((string?)owner[TypeProperty] is not { Length: > 0 } typeName) return false;

            try
            {
                return IsUnknownEnumValue(typeName, property.Name, (long)property.Value);
            }
            catch
            {
                return false;
            }
        }

        public static bool IsUnknownEnumValue(string typeName, string propertyName, long number)
        {
            var enumType = ResolveEnumType(typeName, propertyName);
            if (enumType == null) return false;

            try
            {
                return !Enum.IsDefined(enumType, Convert.ChangeType(number, Enum.GetUnderlyingType(enumType)));
            }
            catch
            {
                return false;
            }
        }

        private static Type? ResolveEnumType(string typeName, string propertyName)
        {
            var ownerType = typeCache.GetOrAdd(typeName, static name =>
            {
                try { return Type.GetType(name, throwOnError: false); }
                catch { return null; }
            });

            if (ownerType == null) return null;

            return enumCache.GetOrAdd((ownerType, propertyName), static key =>
            {
                try
                {
                    var property = key.Owner.GetProperty(key.Property, BindingFlags.Public | BindingFlags.Instance);
                    if (property?.PropertyType is not { IsEnum: true } type) return null;

                    return type.GetCustomAttribute<FlagsAttribute>() == null ? type : null;
                }
                catch
                {
                    return null;
                }
            });
        }

        public static string? GetMissingPluginName(Exception exception)
        {
            for (var inner = exception; inner != null; inner = inner.InnerException)
            {
                if (inner is ItemSerializerOptions.DisallowedTypeException) return null;
            }

            var message = exception.ToString();
            const string marker = "Error resolving type specified in JSON '";

            var start = message.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return null;

            start += marker.Length;
            var end = message.IndexOf('\'', start);
            if (end < 0) return null;

            var typeName = message[start..end];
            var parts = typeName.Split(',');

            return parts.Length >= 2 ? parts[1].Trim() : parts[0].Trim();
        }
    }
}
