using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Procurement.Suppliers.TME.Http
{
    /// <summary>
    /// Reading TME API v2 answers (30 nov 2026). The documentation Leen pasted gives the endpoints
    /// and the envelope ({"status":"OK","data":{"elements":[...]}}, search: data.products), but not
    /// the fields of one product. So fields are looked up by several likely names, case-insensitive
    /// (snake_case as in the rest of v2, and v1's names), and every product is written to the
    /// sourcing log once so the real names can be checked and these lists narrowed.
    /// </summary>
    internal static class TmeJson
    {
        public static JObject Parse(string json)
        {
            var root = JObject.Parse(json);
            var status = Str(root, "status");
            if (status != null && !string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"TME API status '{status}': {root.ToString(Newtonsoft.Json.Formatting.None)}");
            return root;
        }

        /// <summary>data.elements, or for /products/search data.products(.elements).</summary>
        public static List<JObject> Elements(JObject root, params string[] containers)
        {
            var data = Get(root, "data") as JObject ?? root;
            foreach (var name in containers.Concat(new[] { "elements", "products", "product_list" }))
            {
                var token = Get(data, name);
                if (token is JArray array) return array.OfType<JObject>().ToList();
                if (token is JObject obj)
                {
                    var inner = Get(obj, "elements") ?? Get(obj, "items") ?? Get(obj, "product_list");
                    if (inner is JArray innerArray) return innerArray.OfType<JObject>().ToList();
                    // Keyed by symbol: {"BAT-CR2032/VA": {...}} (30 nov 2026, layout still unverified).
                    if (inner == null && obj.Properties().Any() && obj.Properties().All(p => p.Value is JObject))
                        return obj.Properties().Select(p => (JObject)p.Value).ToList();
                }
            }
            return new List<JObject>();
        }

        /// <summary>A property by any of the names, case-insensitive and ignoring "_".</summary>
        public static JToken Get(JObject obj, params string[] names)
        {
            if (obj == null) return null;
            foreach (var name in names)
            {
                var wanted = Normalize(name);
                var match = obj.Properties().FirstOrDefault(p => Normalize(p.Name) == wanted);
                if (match != null && match.Value.Type != JTokenType.Null) return match.Value;
            }
            return null;
        }

        /// <summary>An array by any of the names, also when it is wrapped in an object ({"list":[...]}).</summary>
        public static JArray ArrayOf(JObject obj, params string[] names)
        {
            var token = Get(obj, names);
            if (token is JArray array) return array;
            if (token is JObject wrapper)
                return (Get(wrapper, "elements", "list", "items", "price_list", "prices") as JArray);
            return null;
        }

        public static string Str(JObject obj, params string[] names)
        {
            var token = Get(obj, names);
            if (token == null) return null;
            if (token is JObject nested) return Str(nested, "name", "value", "symbol");
            return token.Type == JTokenType.Array ? null : Invariant(token);
        }

        public static int Int(JObject obj, params string[] names)
        {
            var token = Get(obj, names);
            if (token is JObject nested) return Int(nested, "amount", "quantity", "value");
            return token != null && decimal.TryParse(Invariant(token), NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
                ? (int)value
                : 0;
        }

        public static decimal Dec(JObject obj, params string[] names)
        {
            var token = Get(obj, names);
            if (token is JObject nested) return Dec(nested, "value", "price", "amount");
            return token != null && decimal.TryParse(Invariant(token), NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
                ? value
                : 0m;
        }

        public static IReadOnlyList<string> Strings(JObject obj, params string[] names)
        {
            var token = Get(obj, names);
            if (token is JArray array) return array.Select(t => t is JObject o ? Str(o, "name", "status", "value") : t.ToString()).Where(s => s != null).ToList();
            return Array.Empty<string>();
        }

        /// <summary>
        /// A value as text without the current culture: JValue.ToString() writes 0.363 as "0,363" on
        /// a Dutch Windows, which the invariant parse then read as 363 (30 nov 2026, Leen: "Volgens mij
        /// zit je een factor 1000 verkeerd").
        /// </summary>
        private static string Invariant(JToken token) =>
            token is JValue value && value.Value is IFormattable formattable
                ? formattable.ToString(null, CultureInfo.InvariantCulture)
                : token.ToString();

        private static string Normalize(string name) => name.Replace("_", string.Empty).ToLowerInvariant();
    }
}
