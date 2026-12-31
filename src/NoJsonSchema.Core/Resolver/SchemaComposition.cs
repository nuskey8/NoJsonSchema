using NoJsonSchema.Core.Schema;

namespace NoJsonSchema.Core.Resolver;

// Project intersections onto the type information used by the generator. Property and
// item intersections stay lazy so recursive object references have a consuming boundary.
sealed class SchemaComposition
{
    readonly Dictionary<string, SchemaNode> definitions = [];
    readonly Dictionary<(SchemaNode, SchemaNode), SchemaNode> intersections = [];

    public SchemaComposition(SchemaNode root)
    {
        foreach (var node in root.Defs.Values) definitions[node.Pointer] = node;
    }

    public SchemaNode ResolveUnionPayload(SchemaNode branch)
    {
        if (branch.Ref == null || !IsBareReference(branch) || !definitions.TryGetValue(branch.Ref, out var target))
            return branch;
        if (target.Ref != null || target.AllOf.Count + target.OneOf.Count + target.AnyOf.Count != 0
            || target.Properties.Count != 0 || target.Not != null || target.Enum != null || target.Const != null)
            return branch;
        // A property-free POCO cannot hold dictionary entries.
        return target.AdditionalProperties != null || (target.Types.Count == 0 && target.Items == null)
            || target.Types.Contains(JsonSchemaType.Object) ? target : branch;
    }

    public bool CanInherit(SchemaNode schema) => schema.AllOf.Count != 0 && CanInherit(schema, []);

    bool CanInherit(SchemaNode schema, HashSet<string> path)
    {
        if (!path.Add(schema.Pointer))
            throw new SchemaLoadException("Cyclic allOf inheritance.", schema.Pointer);
        if (schema.AnyOf.Count != 0 || schema.Ref != null || schema.Not != null) return false;
        var bases = 0;
        foreach (var part in schema.AllOf)
        {
            if (part.Ref is string reference)
            {
                if (++bases > 1 || !IsBareReference(part) || !definitions.TryGetValue(reference, out var parent)
                    || parent.AnyOf.Count != 0 || parent.Ref != null
                    || (parent.AllOf.Count == 0 ? !IsObject(parent) : !CanInherit(parent, path))) return false;
            }
            else if (part.Not != null || !IsObject(part) || part.AllOf.Count + part.AnyOf.Count != 0) return false;
        }
        return bases == 1 && (schema.Types.Count == 0 || (schema.Types.Count == 1 && schema.Types[0] == JsonSchemaType.Object));
    }

    static bool IsObject(SchemaNode node) => node.Types.Contains(JsonSchemaType.Object)
        || node.Properties.Count != 0 || node.AdditionalProperties != null;

    static bool IsBareReference(SchemaNode node) => node.AllOf.Count + node.AnyOf.Count == 0 && !HasShape(node)
        && node.Not == null && node.OneOf.Count == 0;

    static bool HasShape(SchemaNode node) => node.Types.Count + node.Properties.Count + node.Required.Count != 0
        || node.Items != null || node.AdditionalProperties != null || node.Enum != null || node.Const != null
        || node.Format != null;

    // Open unions reserve a final object branch for tags not known to this schema.
    static bool IsTag(SchemaNode node) => node.Required.Count == 1 && node.Properties.Count == 1
        && node.Properties.TryGetValue(node.Required[0], out var property) && property.Const is JsonValue.String;

    static bool IsOpenCase(SchemaNode node) =>
        node.Not is { AnyOf.Count: > 0 } excluded && excluded.AnyOf.All(IsTag);

    public static IReadOnlyList<(string Key, string Value)> ExcludedTags(SchemaNode node)
    {
        if (node.Not == null) return [];
        if (IsTag(node.Not)) return [Tag(node.Not)];
        return IsOpenCase(node) ? [.. node.Not.AnyOf.Select(Tag)] : [];

        static (string, string) Tag(SchemaNode tag) =>
            (tag.Required[0], ((JsonValue.String)tag.Properties[tag.Required[0]].Const!).Value);
    }

    static bool IsObjectChoice(SchemaNode node) => node.OneOf.Count > 0 && (node.Discriminator == null || node.OneOf.Any(b => b.Ref == null))
        && node.OneOf.All(b => b.Properties.Values.Any(p => p.Const is JsonValue.String)
            || b.AllOf.Count != 0 || b.Ref != null);

    public SchemaNode Normalize(SchemaNode node, bool named = false)
    {
        if (node.OneOf.Count > 0 && node.OneOf.All(b => b.Const is JsonValue.String))
            return new SchemaNode { Pointer = node.Pointer, Description = node.Description,
                Types = [JsonSchemaType.String], Enum = node.OneOf.Count == 1 ? null : [.. node.OneOf.Select(b => b.Const!)] };
        if (IsOpenCase(node))
            return new SchemaNode { Pointer = node.Pointer, Types = [JsonSchemaType.Object], AdditionalProperties = SchemaNode.AlwaysTrue };
        if (node.Ref != null && definitions.TryGetValue(node.Ref, out var target) && target.Kind == SchemaNodeKind.AlwaysFalse)
            return SchemaNode.AlwaysFalse;
        if (node.Not == null && node.AllOf.Count == 0 && node.AnyOf.Count == 0 && node.Ref == null
            && (node.Const != null || node.Enum != null || node.Types.Count > 1))
            return NormalizeValues(node);
        if (node.Not == null && node.AllOf.Count == 0 && !IsObjectChoice(node))
        {
            if (node.AnyOf.Count == 0 && (node.Ref == null || (!named && IsBareReference(node)))) return node;
            if (node.Ref == null && !HasShape(node)) return node;
        }
        if (!named && node.Not == null && node.AllOf.Count == 1 && node.AnyOf.Count == 0 && node.Ref == null && !HasShape(node)
            && node.AllOf[0].Ref != null && IsBareReference(node.AllOf[0]))
        {
            CheckKeywords(node);
            return node.AllOf[0];
        }

        var choices = Expand(node, []);
        if (choices.Count == 0) return SchemaNode.AlwaysFalse;
        if (choices.Count == 1 && node.AnyOf.Count == 0) return NormalizeValues(choices[0]);
        return new SchemaNode { Pointer = node.Pointer, Description = node.Description,
            Deprecated = node.Deprecated, AnyOf = choices };
    }

    static SchemaNode NormalizeValues(SchemaNode node)
    {
        var types = node.Types;
        if (types.Count == 0 && (node.Const != null || node.Enum != null))
        {
            IReadOnlyList<JsonValue> values = node.Const != null ? [node.Const] : node.Enum!;
            types = [.. values.Select(value => value switch
            {
                JsonValue.String => JsonSchemaType.String,
                JsonValue.Integer => JsonSchemaType.Integer,
                JsonValue.Number => JsonSchemaType.Number,
                JsonValue.Boolean => JsonSchemaType.Boolean,
                JsonValue.Null => JsonSchemaType.Null,
                JsonValue.Array => JsonSchemaType.Array,
                _ => JsonSchemaType.Object,
            }).Distinct()];
        }
        if (types.Count(t => t != JsonSchemaType.Null) > 1)
            return new SchemaNode { Pointer = node.Pointer, Description = node.Description,
                AnyOf = [.. types.Select(t => Project([t]))] };
        if (types == node.Types && (node.Enum == null || node.Enum.All(v => v is JsonValue.String))) return node;
        return Project(types);

        SchemaNode Project(IReadOnlyList<JsonSchemaType> selected) => new()
        {
            Pointer = node.Pointer, Description = node.Description, Deprecated = node.Deprecated,
            Types = selected, Format = node.Format, Const = node.Const,
            Enum = selected.Contains(JsonSchemaType.String) ? node.Enum?.OfType<JsonValue.String>().ToList() : null,
            Properties = node.Properties, Required = node.Required, Items = node.Items,
            AdditionalProperties = node.AdditionalProperties, Not = node.Not, OneOf = node.OneOf,
        };
    }

    static void CheckKeywords(SchemaNode node)
    {
        if (node.Not is { } excluded && !IsTag(excluded) && (excluded.Types.Count != 1 || excluded.Types[0] != JsonSchemaType.Null
            || excluded.Ref != null || excluded.Const != null || excluded.Enum != null || excluded.Not != null
            || excluded.AllOf.Count + excluded.AnyOf.Count + excluded.OneOf.Count + excluded.Extensions.Count != 0))
            throw new SchemaLoadException("Unsupported not constraint in composition.", node.Pointer);
        if ((node.OneOf.Count != 0 && !IsObjectChoice(node)) || node.PrefixItems.Count != 0
            || node.Extensions.Keys.Any(k => k is "if" or "then" or "else" or "dependentSchemas" or "patternProperties"))
            throw new SchemaLoadException("Unsupported constraint in schema composition.", node.Pointer);
    }

    List<SchemaNode> Expand(SchemaNode node, HashSet<string> path)
    {
        if (node.Kind == SchemaNodeKind.AlwaysFalse) return [];
        if (IsOpenCase(node)) return [Normalize(node)];
        CheckKeywords(node);
        if (node.Not == null && node.Ref == null && node.AllOf.Count == 0 && node.AnyOf.Count == 0 && node.OneOf.Count == 0) return [node];
        List<SchemaNode> result = [new() { Pointer = node.Pointer }];
        if (node.Ref is string reference)
        {
            if (!definitions.TryGetValue(reference, out var target) || !path.Add(reference))
                throw new SchemaLoadException($"Unresolved or cyclic composition reference '{reference}'.", node.Pointer);
            result = Expand(target, path);
            path.Remove(reference);
        }
        foreach (var part in node.AllOf)
        {
            // Conditional envelope checks add validation to an existing message union.
            if (node.AnyOf.Count > 0 && part.Defs.Count > 0 && part.AnyOf.Count > 0
                && part.AnyOf.All(b => b.Extensions.ContainsKey("if"))) continue;
            result = Intersect(result, Expand(part, path), node.Pointer);
        }
        result = Intersect(result, [node], node.Pointer);
        foreach (var alternatives in new[] { node.AnyOf, node.OneOf })
            if (alternatives.Count != 0)
                result = Intersect(result, [.. alternatives.SelectMany(b => Expand(b, path))], node.Pointer);
        if (node.Not != null && !IsTag(node.Not))
        {
            var nonNull = new SchemaNode { Types = [JsonSchemaType.String, JsonSchemaType.Number,
                JsonSchemaType.Boolean, JsonSchemaType.Array, JsonSchemaType.Object] };
            result = Intersect(result, [nonNull], node.Pointer);
        }
        return result;
    }

    List<SchemaNode> Intersect(List<SchemaNode> left, List<SchemaNode> right, string pointer)
    {
        var result = new List<SchemaNode>();
        foreach (var a in left)
        foreach (var b in right)
        {
            var types = a.Types.Count == 0 ? b.Types : a.Types;
            if (a.Types.Count != 0 && b.Types.Count != 0)
            {
                var common = a.Types.Intersect(b.Types).ToList();
                if ((a.Types.Contains(JsonSchemaType.Number) && b.Types.Contains(JsonSchemaType.Integer))
                    || (b.Types.Contains(JsonSchemaType.Number) && a.Types.Contains(JsonSchemaType.Integer)))
                    if (!common.Contains(JsonSchemaType.Integer)) common.Add(JsonSchemaType.Integer);
                if (common.Count == 0) continue;
                types = common;
            }
            IReadOnlyList<JsonValue>? values = a.Enum == null ? b.Enum : b.Enum == null ? a.Enum : [.. a.Enum.Intersect(b.Enum)];
            if (values?.Count == 0 || (a.Const != null && b.Const != null && a.Const != b.Const)) continue;
            if (result.Count >= 4096)
                throw new SchemaLoadException("Composition expands to more than 4096 alternatives.", pointer);
            var properties = a.Properties.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
            foreach (var (key, value) in b.Properties)
                properties[key] = properties.TryGetValue(key, out var prior) ? Combine(prior, value)! : value;
            result.Add(new SchemaNode
            {
                Pointer = pointer, Description = b.Description ?? a.Description, Deprecated = a.Deprecated || b.Deprecated,
                Types = types, Format = b.Format ?? a.Format, Enum = values, Const = b.Const ?? a.Const,
                Required = [.. a.Required.Union(b.Required)], Properties = properties,
                Items = Combine(a.Items, b.Items), AdditionalProperties = Combine(a.AdditionalProperties, b.AdditionalProperties),
            });
        }
        return result;
    }

    SchemaNode? Combine(SchemaNode? a, SchemaNode? b)
    {
        if (a == null || a.Kind == SchemaNodeKind.AlwaysTrue) return b;
        if (b == null || b.Kind == SchemaNodeKind.AlwaysTrue || ReferenceEquals(a, b)) return a;
        if (a.Ref != null && a.Ref == b.Ref && IsBareReference(a) && IsBareReference(b)) return a;
        if (a.Kind == SchemaNodeKind.AlwaysFalse || b.Kind == SchemaNodeKind.AlwaysFalse) return SchemaNode.AlwaysFalse;
        if (!intersections.TryGetValue((a, b), out var combined))
            intersections[(a, b)] = combined = new SchemaNode { Pointer = b.Pointer, AllOf = [a, b] };
        return combined;
    }
}
