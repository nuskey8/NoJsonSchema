using NoJsonSchema.Core.Ir;
using NoJsonSchema.Core.Naming;
using NoJsonSchema.Core.Schema;

namespace NoJsonSchema.Core.Resolver;

/// <summary>
/// Lowers a <see cref="JsonSchemaDocument"/> into the <see cref="TypeGraph"/> consumed by the emitter.
/// </summary>
/// <remarks>
/// Currently supports: object / array / primitive / $ref / nullable (via <c>type: [..., "null"]</c>),
/// string enums, anyOf unions and allOf intersections. Value constraints such as const are
/// used for type inference but are not validated by generated readers.
/// </remarks>
public sealed class TypeGraphBuilder
{
    readonly NameFactory names = new();
    readonly RefResolver refs = new();
    readonly Dictionary<SchemaNode, TypeRef?> activeCompositions = [];
    TypeRef.Named? arbitraryJson;
    SchemaComposition composition = null!;
    readonly Dictionary<string, string> definitionTypeNames = new(StringComparer.Ordinal);
    readonly Dictionary<string, TypeDescriptor> descriptors = new(StringComparer.Ordinal);
    /// <summary>
    /// $defs entries that are nothing more than a re-named primitive (e.g. <c>{ "type": "string" }</c>
    /// or a DAP <c>_enum</c>-only definition). Stored by JSON pointer so $ref-resolution can swap them
    /// in directly without minting a C# type.
    /// </summary>
    readonly Dictionary<string, TypeRef> primitiveAliases = new(StringComparer.Ordinal);
    /// <summary>C# type names requested to materialise as <see cref="TypeStyle.ReadonlyRecordStruct"/>.</summary>
    HashSet<string> valueObjectTypes = new(StringComparer.Ordinal);
    /// <summary>Polymorphic base name → list of branch C# type names that need their BaseTypeName retro-fitted.</summary>
    readonly Dictionary<string, List<string>> polymorphicBranchTypeNames = new(StringComparer.Ordinal);

    /// <summary>
    /// Build a graph from <paramref name="document"/>. Names reserved via <paramref name="reservedNames"/>
    /// are excluded from the candidate pool (used to keep the namespace-wide <c>{Ns}Serializer</c> name free).
    /// <paramref name="valueObjectTypeNames"/> requests <see cref="TypeStyle.ReadonlyRecordStruct"/>
    /// for the named $defs entries.
    /// </summary>
    public TypeGraph Build(
        JsonSchemaDocument document,
        IEnumerable<string>? reservedNames = null,
        HashSet<string>? valueObjectTypeNames = null,
        HashSet<string>? includedTypeNames = null)
        => Build(document, reservedNames, valueObjectTypeNames, includedTypeNames, AllOfStrategy.Inherit);

    internal TypeGraph Build(JsonSchemaDocument document, IEnumerable<string>? reservedNames,
        HashSet<string>? valueObjectTypeNames, HashSet<string>? includedTypeNames, AllOfStrategy allOfStrategy)
    {
        if (reservedNames is not null)
        {
            foreach (var n in reservedNames) names.ReserveTypeName(n);
        }
        if (valueObjectTypeNames is not null)
        {
            valueObjectTypes = valueObjectTypeNames;
        }

        // Pass 1: classify each $defs entry. Bare primitive defs (e.g. `{ "type": "string" }` or
        // DAP `_enum`-only entries) are recorded as primitive aliases and skip C# type generation.
        // Everything else gets a unique C# name and is registered with the ref resolver.
        var namedSchemas = new List<(string Name, SchemaNode Schema)>(document.Root.Defs.Count);
        composition = new SchemaComposition(document.Root);
        foreach (var (key, original) in document.Root.Defs)
        {
            var schema = (original.Discriminator != null && original.OneOf.All(b => b.Ref != null)) || (allOfStrategy == AllOfStrategy.Inherit && composition.CanInherit(original))
                ? original : composition.Normalize(original, named: true);
            if (schema.Kind == SchemaNodeKind.AlwaysFalse && original.Kind != SchemaNodeKind.AlwaysFalse)
                throw new SchemaLoadException("Composition has no matching type.", original.Pointer);
            if (schema.AnyOf.Count == 0 && schema.AllOf.Count == 0 && schema.OneOf.Count == 0
                && (schema.Items != null || schema.Types.Contains(JsonSchemaType.Array)
                    || schema.Types.Contains(JsonSchemaType.Null)
                    || ((original.AllOf.Count > 0 || original.Ref != null || schema.Kind == SchemaNodeKind.AlwaysTrue)
                        && !IsObjectLike(schema) && !IsStringEnum(schema, out _))))
                schema = new SchemaNode { Pointer = original.Pointer, Description = original.Description, AnyOf = [schema] };
            if (TryClassifyAsPrimitiveAlias(schema, out var aliasRef))
            {
                primitiveAliases[schema.Pointer] = aliasRef;
                continue;
            }
            var typeName = MakeTypeName(key, schema);
            var originalName = NameFactory.ToTypeIdentifier(key);
            if (!definitionTypeNames.ContainsKey(originalName)) definitionTypeNames.Add(originalName, typeName);
            refs.Register(schema.Pointer, typeName);
            namedSchemas.Add((typeName, schema));
        }

        // Pass 2: materialise descriptors. Inline nested objects discovered during this pass are
        // appended with synthesised names.
        foreach (var (name, schema) in namedSchemas)
        {
            descriptors[name] = BuildNamedDescriptor(name, schema);
        }

        // Resolve the root reference. If the root itself is an inline object, it produces a fresh type.
        var root = document.Root;
        if (root.AllOf.Count != 0 && root.AnyOf.Count == 0)
        {
            var resolved = composition.Normalize(root);
            if (resolved.Kind == SchemaNodeKind.AlwaysFalse)
                throw new SchemaLoadException("Composition has no matching type.", root.Pointer);
            root = resolved.Ref != null || IsObjectLike(resolved) || resolved.AnyOf.Count > 0
                ? resolved : new SchemaNode { Pointer = root.Pointer, AnyOf = [resolved] };
        }
        var rootRef = BuildTypeRef(root, contextHint: "Root");

        RetrofitPolymorphicBases();
        ValidateValueObjectConstraints();
        ValidateUnionConstraints();

        if (includedTypeNames is { Count: > 0 })
        {
            ApplyIncludeFilter(includedTypeNames);
        }

        return new TypeGraph
        {
            Types = descriptors,
            Root = rootRef,
        };
    }

    /// <summary>
    /// Restrict the graph to <paramref name="seeds"/> plus their transitive dependencies. Seeds are
    /// matched after PascalCase normalisation so user-facing names like <c>"User"</c> /
    /// <c>"user"</c> both find a <c>$defs/User</c> entry.
    /// </summary>
    void ApplyIncludeFilter(HashSet<string> seeds)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();

        foreach (var raw in seeds)
        {
            var normalised = NameFactory.ToTypeIdentifier(raw);
            if (definitionTypeNames.TryGetValue(normalised, out var actualName)) normalised = actualName;
            if (!descriptors.ContainsKey(normalised))
            {
                throw new SchemaLoadException(
                    $"--include-type '{raw}' did not match any generated type (looked up as '{normalised}').",
                    "#");
            }
            queue.Enqueue(normalised);
        }

        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!keep.Add(name)) continue;
            if (!descriptors.TryGetValue(name, out var desc)) continue;
            foreach (var dep in DependenciesOf(desc))
            {
                if (!keep.Contains(dep)) queue.Enqueue(dep);
            }
        }

        foreach (var key in descriptors.Keys.ToList())
        {
            if (!keep.Contains(key)) descriptors.Remove(key);
        }
    }

    static IEnumerable<string> DependenciesOf(TypeDescriptor desc)
    {
        if (desc is UnionTypeDescriptor union)
        {
            foreach (var branch in union.Cases)
                if (branch.Type is not null)
                    foreach (var n in CollectNamedRefs(branch.Type)) yield return n;
        }
        if (desc is not ObjectTypeDescriptor obj) yield break;

        if (obj.BaseTypeName is not null) yield return obj.BaseTypeName;
        if (obj.Polymorphic is not null)
        {
            foreach (var b in obj.Polymorphic.Branches) yield return b.TypeName;
        }
        foreach (var p in obj.Properties)
        {
            foreach (var n in CollectNamedRefs(p.Type)) yield return n;
        }
        if (obj.AdditionalProperties is not null)
        {
            foreach (var n in CollectNamedRefs(obj.AdditionalProperties)) yield return n;
        }
    }

    static IEnumerable<string> CollectNamedRefs(TypeRef t)
    {
        switch (t)
        {
            case TypeRef.Named n: yield return n.Name; break;
            case TypeRef.Array a: foreach (var x in CollectNamedRefs(a.Element)) yield return x; break;
            case TypeRef.Dictionary d: foreach (var x in CollectNamedRefs(d.Value)) yield return x; break;
            case TypeRef.Nullable nu: foreach (var x in CollectNamedRefs(nu.Inner)) yield return x; break;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    TypeStyle StyleFor(string typeName)
        => valueObjectTypes.Contains(typeName) ? TypeStyle.ReadonlyRecordStruct : TypeStyle.Class;

    /// <summary>
    /// For every polymorphic base discovered in Pass 2, rewrite each branch's <c>BaseTypeName</c>
    /// to point at the base. Branches were registered before the base existed, so we patch them
    /// here in place via record-with.
    /// </summary>
    void RetrofitPolymorphicBases()
    {
        foreach (var (baseName, branchNames) in polymorphicBranchTypeNames)
        {
            foreach (var branchName in branchNames)
            {
                if (!descriptors.TryGetValue(branchName, out var d) || d is not ObjectTypeDescriptor branch)
                {
                    throw new SchemaLoadException(
                        $"Polymorphic base '{baseName}' references branch '{branchName}' which is not an object type.",
                        branchName);
                }
                if (branch.BaseTypeName is not null && branch.BaseTypeName != baseName)
                {
                    throw new SchemaLoadException(
                        $"Branch '{branchName}' already inherits '{branch.BaseTypeName}' — cannot also extend polymorphic base '{baseName}'.",
                        branch.SourcePointer);
                }
                descriptors[branchName] = branch with { BaseTypeName = baseName };
            }
        }
    }

    /// <summary>
    /// After Pass 2 finishes, scan the graph for value-object types that are also referenced as a
    /// base by another type — that's the same conflict as a value object having its own base, but
    /// can only be detected once every descriptor is in place.
    /// </summary>
    void ValidateValueObjectConstraints()
    {
        if (valueObjectTypes.Count == 0) return;

        foreach (var kv in descriptors)
        {
            if (kv.Value is not ObjectTypeDescriptor obj || obj.BaseTypeName is null) continue;
            if (valueObjectTypes.Contains(obj.BaseTypeName))
            {
                throw new SchemaLoadException(
                    $"Type '{obj.BaseTypeName}' is marked as a value object (readonly record struct) but is used as the base type of '{obj.Name}'. " +
                    "Value-object types must be leaf definitions; remove the --value-object request for '" + obj.BaseTypeName + "' or refactor the schema.",
                    obj.SourcePointer);
            }
        }
    }

    void ValidateUnionConstraints()
    {
        foreach (var union in descriptors.Values.OfType<UnionTypeDescriptor>())
            Visit(union, new HashSet<string>(StringComparer.Ordinal));

        void CheckPayload(TypeRef? type, string pointer)
        {
            switch (type)
            {
                case null:
                case TypeRef.Primitive: return;
                case TypeRef.Nullable nullable: CheckPayload(nullable.Inner, pointer); return;
                case TypeRef.Array array: CheckPayload(array.Element, pointer); return;
                case TypeRef.Dictionary dictionary: CheckPayload(dictionary.Value, pointer); return;
                case TypeRef.Named named when descriptors.TryGetValue(named.Name, out var descriptor)
                    && descriptor is not OpaqueTypeDescriptor: return;
                default: throw new SchemaLoadException("Unsupported anyOf payload type.", pointer);
            }
        }

        void Visit(UnionTypeDescriptor union, HashSet<string> path)
        {
            if (!path.Add(union.Name))
                throw new SchemaLoadException("anyOf cycle has no consuming object/array boundary.", union.SourcePointer);
            foreach (var branch in union.Cases)
            {
                CheckPayload(branch.Type, union.SourcePointer);
                var type = branch.Type is TypeRef.Nullable nullable ? nullable.Inner : branch.Type;
                if (type is TypeRef.Named named && descriptors[named.Name] is UnionTypeDescriptor nested)
                    Visit(nested, path);
            }
            path.Remove(union.Name);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Building descriptors for names that are known up-front (i.e. $defs entries).
    // ---------------------------------------------------------------------------------------------

    TypeDescriptor BuildNamedDescriptor(string name, SchemaNode schema)
    {
        if (schema.Ref is not null)
        {
            // Surface ref errors (incl. external $ref) at $defs-time, before any property tries to use it.
            if (!TryResolveAlias(schema.Ref, out _))
            {
                _ = refs.ResolveToName(schema.Ref, schema.Pointer);
            }
            return new OpaqueTypeDescriptor
            {
                Name = name,
                SourcePointer = schema.Pointer,
                Reason = "$ref alias at $defs root (not lowered yet)",
            };
        }

        if (schema.AnyOf.Count > 0) return BuildUnionDescriptor(name, schema);

        if (IsStringEnum(schema, out var enumValues))
        {
            return BuildEnumDescriptor(name, schema, enumValues);
        }

        // OpenAPI / discriminator-driven polymorphism: oneOf + discriminator → abstract base type.
        if (schema.OneOf.Count > 0 && schema.Discriminator is not null
            && TryBuildPolymorphicDescriptor(name, schema, out var polyDesc))
        {
            return polyDesc;
        }

        if (schema.AllOf.Count > 0 && TryBuildAllOfDescriptor(name, schema, out var allOfDesc))
        {
            return allOfDesc;
        }

        if (TryDetectUnsupported(schema, out var reason))
        {
            return new OpaqueTypeDescriptor
            {
                Name = name,
                SourcePointer = schema.Pointer,
                Description = schema.Description,
                Deprecated = schema.Deprecated,
                Reason = reason,
            };
        }

        if (IsObjectLike(schema))
        {
            return BuildObjectDescriptor(name, schema);
        }

        // A named, non-object scalar/array root — emit as opaque for now; later passes can fold
        // these into a typedef-like alias.
        return new OpaqueTypeDescriptor
        {
            Name = name,
            SourcePointer = schema.Pointer,
            Description = schema.Description,
            Deprecated = schema.Deprecated,
            Reason = "non-object named root (not supported)",
        };
    }

    string MakeTypeName(string hint, SchemaNode schema)
    {
        var identifier = NameFactory.ToTypeIdentifier(hint);
        if (schema.AnyOf.Count > 0 && (identifier is "Value" or "HasValue" or "TryGetValue"
            || (identifier.StartsWith("FromCase", StringComparison.Ordinal)
                && int.TryParse(identifier.Substring(8), out var index) && index > 0 && index <= schema.AnyOf.Count)))
            hint = identifier + "Union";
        return names.MakeUniqueTypeName(hint);
    }

    UnionTypeDescriptor BuildUnionDescriptor(string name, SchemaNode schema)
    {
        if (schema.OneOf.Count > 0 || schema.Not != null)
            throw new SchemaLoadException("Unsupported composition with anyOf.", schema.Pointer);

        var cases = new List<UnionCase>();
        foreach (var alternative in schema.AnyOf)
        {
            var branch = composition.ResolveUnionPayload(composition.Normalize(alternative));
            if (branch.Kind == SchemaNodeKind.AlwaysFalse) continue;
            var caseName = names.MakeUniqueTypeName(name + "Case" + (cases.Count + 1));
            var isNull = branch.Ref is null && branch.AllOf.Count == 0 && branch.OneOf.Count == 0
                && branch.AnyOf.Count == 0 && branch.Not is null
                && branch.Types.Count == 1 && branch.Types[0] == JsonSchemaType.Null;
            // A nested intersection may distribute the outer tag over all of its alternatives.
            var source = branch.AnyOf.Count > 0 ? alternative : branch;
            var tags = new List<(string Key, string Value)>();
            var hint = name;
            foreach (var (key, property) in source.Properties.Reverse())
            {
                var resolved = property.AllOf.Count == 0 ? property : composition.Normalize(property);
                if (resolved.Const is JsonValue.String literal && source.Required.Contains(key))
                {
                    tags.Add((key, literal.Value));
                    var prefix = NameFactory.ToTypeIdentifier(literal.Value);
                    if (!hint.StartsWith(prefix, StringComparison.Ordinal)) hint = prefix + hint;
                }
                else if (resolved.Types.Count == 1 && resolved.Types[0] == JsonSchemaType.Null)
                    hint = "No" + NameFactory.ToTypeIdentifier(key) + hint;
            }
            if (source.Not != null && SchemaComposition.ExcludedTags(source).Count > 0)
                hint = "Other" + hint;
            var type = isNull ? null : BuildTypeRef(branch, hint == name ? caseName + "Value" : hint);
            if (type is TypeRef.Any && branch.Types.Contains(JsonSchemaType.Object))
                type = new TypeRef.Dictionary(TypeRef.Any.Instance);
            if (type != null) type = MaterializeAny(type);
            if (type is TypeRef.Unsupported)
                throw new SchemaLoadException("anyOf requires typed branches supported by the generator.", branch.Pointer);
            cases.Add(new UnionCase(caseName, type)
            {
                Tags = tags,
                ExcludedTags = SchemaComposition.ExcludedTags(alternative),
                IsFallback = type == arbitraryJson && type != null,
            });
        }
        if (cases.Count == 0) throw new SchemaLoadException("No viable anyOf branch.", schema.Pointer);
        return new UnionTypeDescriptor
        {
            Name = name, SourcePointer = schema.Pointer,
            Description = schema.Description, Deprecated = schema.Deprecated, Cases = cases,
        };
    }

    // An unconstrained case can contain a whole JSON tree. Reuse the typed readers
    // recursively instead of emitting the ordinary object? placeholder that skips input.
    TypeRef MaterializeAny(TypeRef type)
    {
        switch (type)
        {
            case TypeRef.Array array: return new TypeRef.Array(MaterializeAny(array.Element));
            case TypeRef.Dictionary map: return new TypeRef.Dictionary(MaterializeAny(map.Value));
            case TypeRef.Nullable nullable: return TypeRef.MakeNullable(MaterializeAny(nullable.Inner));
            case TypeRef.Any:
                if (arbitraryJson != null) return arbitraryJson;
                var name = names.MakeUniqueTypeName("JsonValue");
                arbitraryJson = new TypeRef.Named(name);
                TypeRef?[] types = [TypeRef.PrimitiveString, TypeRef.PrimitiveBoolean, TypeRef.PrimitiveInt64,
                    TypeRef.PrimitiveDouble, new TypeRef.Array(arbitraryJson), new TypeRef.Dictionary(arbitraryJson), null];
                descriptors[name] = new UnionTypeDescriptor
                {
                    Name = name, SourcePointer = "#",
                    Cases = [.. types.Select((t, i) => new UnionCase(name + "Case" + (i + 1), t))],
                };
                return arbitraryJson;
            default: return type;
        }
    }

    ObjectTypeDescriptor BuildObjectDescriptor(string name, SchemaNode schema)
    {
        var siblings = new HashSet<string>(StringComparer.Ordinal);
        var properties = new List<PropertyDescriptor>(schema.Properties.Count);
        var requiredSet = schema.Required.Count == 0
            ? null
            : new HashSet<string>(schema.Required, StringComparer.Ordinal);

        foreach (var (jsonName, propSchema) in schema.Properties)
        {
            var (typeRef, hasNull) = BuildPropertyTypeRef(name, jsonName, propSchema);
            var propName = ResolvePropertyName(name, jsonName, siblings);

            properties.Add(new PropertyDescriptor
            {
                Name = propName,
                JsonName = jsonName,
                Type = typeRef,
                IsRequired = requiredSet?.Contains(jsonName) ?? false,
                IsNullable = hasNull,
                Description = propSchema.Description,
                SourcePointer = propSchema.Pointer,
            });
        }

        var (additional, denied) = ResolveAdditionalProperties(schema, name);

        return new ObjectTypeDescriptor
        {
            Name = name,
            Style = StyleFor(name),
            SourcePointer = schema.Pointer,
            Description = schema.Description,
            Deprecated = schema.Deprecated,
            Properties = properties,
            AdditionalProperties = additional,
            AdditionalPropertiesDenied = denied,
        };
    }

    /// <summary>
    /// Try to interpret <paramref name="schema"/>'s <c>allOf</c> as an "inherit + extend" pattern:
    /// at most one <c>$ref</c> branch (the base) plus zero or more inline object branches whose
    /// properties are merged into the resulting descriptor.
    /// </summary>
    bool TryBuildAllOfDescriptor(string name, SchemaNode schema, out TypeDescriptor descriptor)
    {
        descriptor = null!;
        if (schema.AllOf.Count == 0) return false;
        if (!TryComposeObjectShape(name, schema,
                out var baseName, out var properties, out var additional, out var denied))
            return false;

        // Value-object types cannot inherit — surface this as a build error before we generate code.
        if (valueObjectTypes.Contains(name) && baseName is not null)
        {
            throw new SchemaLoadException(
                $"Type '{name}' is marked as a value object (readonly record struct) but uses 'allOf' to inherit from '{baseName}'. " +
                "Value-object types must be leaf definitions (no allOf base).",
                schema.Pointer);
        }

        descriptor = new ObjectTypeDescriptor
        {
            Name = name,
            Style = StyleFor(name),
            SourcePointer = schema.Pointer,
            Description = schema.Description,
            Deprecated = schema.Deprecated,
            BaseTypeName = baseName,
            Properties = properties,
            AdditionalProperties = additional,
            AdditionalPropertiesDenied = denied,
        };
        return true;
    }

    /// <summary>
    /// Shared shape-collector for object descriptors: walks the schema's <c>allOf</c> (extracting a
    /// single base <c>$ref</c> and any inline branches), combines that with the schema's own
    /// <c>properties</c>, and produces the (base, properties, additionalProperties, denied) tuple.
    /// </summary>
    /// <remarks>
    /// Used by both <see cref="TryBuildAllOfDescriptor"/> and <see cref="TryBuildPolymorphicDescriptor"/>
    /// — a polymorphic base ($oneOf + discriminator$) is allowed to *also* declare its own
    /// properties and inherit via allOf, so both code paths share this logic. Returns false when the
    /// schema's <c>allOf</c> contains unsupported shapes (multiple bases, nested composition, etc.)
    /// so callers can fall back to opaque.
    /// </remarks>
    bool TryComposeObjectShape(string name, SchemaNode schema,
        out string? baseName,
        out List<PropertyDescriptor> properties,
        out TypeRef? additional,
        out bool denied)
    {
        baseName = null;
        properties = [];
        additional = null;
        denied = false;

        var inlineBranches = new List<SchemaNode>();
        foreach (var branch in schema.AllOf)
        {
            if (branch.Ref is not null)
            {
                // Primitive aliases can't serve as a base — fall back to flat composition.
                if (TryResolveAlias(branch.Ref, out _)) return false;
                if (baseName is not null) return false; // multiple bases — fall back to opaque
                baseName = refs.ResolveToName(branch.Ref, branch.Pointer);
                continue;
            }

            if (branch.Kind != SchemaNodeKind.Object) return false;
            if (branch.AllOf.Count > 0 || branch.OneOf.Count > 0 || branch.AnyOf.Count > 0 || branch.Not is not null)
                return false;
            inlineBranches.Add(branch);
        }

        // Aggregate required from the schema's own + every inline allOf branch.
        var requiredAll = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in schema.Required) requiredAll.Add(r);
        foreach (var b in inlineBranches)
            foreach (var r in b.Required) requiredAll.Add(r);

        var seenJson = new HashSet<string>(StringComparer.Ordinal);
        var siblings = new HashSet<string>(StringComparer.Ordinal);

        // Inherited base properties (full chain). Used to detect narrowing overrides — same JSON
        // name + same type → inherited as-is; different type → emit with `new` modifier.
        var inherited = new Dictionary<string, PropertyDescriptor>(StringComparer.Ordinal);
        if (baseName is not null
            && descriptors.TryGetValue(baseName, out var baseDescriptor)
            && baseDescriptor is ObjectTypeDescriptor baseObj)
        {
            foreach (var bp in WalkInheritedProperties(baseObj))
            {
                inherited[bp.JsonName] = bp;
                siblings.Add(bp.Name);
            }
        }

        // Process schema's own properties first (they take precedence on duplicate JSON names),
        // then each inline allOf branch's properties. Captured as a single list because C# doesn't
        // let local functions capture `out` parameters.
        var aggregate = properties;
        AddFromProps(schema.Properties);
        foreach (var b in inlineBranches) AddFromProps(b.Properties);

        if (schema.AdditionalProperties is not null)
        {
            (additional, denied) = ResolveAdditionalProperties(schema, name);
        }
        foreach (var b in inlineBranches)
        {
            if (b.AdditionalProperties is null) continue;
            var (a, d) = ResolveAdditionalProperties(b, name);
            additional ??= a;
            denied = denied || d;
        }

        return true;

        void AddFromProps(IEnumerable<KeyValuePair<string, SchemaNode>> props)
        {
            foreach (var (jsonName, propSchema) in props)
            {
                if (!seenJson.Add(jsonName)) continue;

                var (typeRef, hasNull) = BuildPropertyTypeRef(name, jsonName, propSchema);

                if (inherited.TryGetValue(jsonName, out var inheritedProp))
                {
                    if (Equals(inheritedProp.Type, typeRef) && inheritedProp.IsNullable == hasNull)
                        continue; // exact match → inherit as-is

                    aggregate.Add(new PropertyDescriptor
                    {
                        Name = inheritedProp.Name,
                        JsonName = jsonName,
                        Type = typeRef,
                        IsRequired = requiredAll.Contains(jsonName),
                        IsNullable = hasNull,
                        Description = propSchema.Description,
                        SourcePointer = propSchema.Pointer,
                        HidesBaseProperty = true,
                    });
                    continue;
                }

                var propName = ResolvePropertyName(name, jsonName, siblings);
                aggregate.Add(new PropertyDescriptor
                {
                    Name = propName,
                    JsonName = jsonName,
                    Type = typeRef,
                    IsRequired = requiredAll.Contains(jsonName),
                    IsNullable = hasNull,
                    Description = propSchema.Description,
                    SourcePointer = propSchema.Pointer,
                });
            }
        }
    }

    /// <summary>
    /// Build an abstract base ObjectTypeDescriptor for a <c>oneOf + discriminator</c> family.
    /// All branches must be <c>$ref</c>s; their descriptors get their <c>BaseTypeName</c> retro-fitted
    /// to the new polymorphic base during post-processing.
    /// </summary>
    bool TryBuildPolymorphicDescriptor(string name, SchemaNode schema, out TypeDescriptor descriptor)
    {
        descriptor = null!;
        var disc = schema.Discriminator;
        if (disc is null) return false;

        // Collect (discriminator value, target type name) for each branch.
        var branches = new List<PolymorphicBranch>(schema.OneOf.Count);
        var branchTypeNames = new List<string>(schema.OneOf.Count);

        // Helper: derive a discriminator value for the given $ref. Explicit mapping wins; otherwise
        // we fall back to the PascalCase short name (so "#/components/schemas/Cat" → "Cat").
        foreach (var branch in schema.OneOf)
        {
            if (branch.Ref is null) return false; // every branch must be a $ref for now

            // Resolve to the C# type name.
            var typeName = refs.ResolveToName(branch.Ref, branch.Pointer);
            branchTypeNames.Add(typeName);

            // Find the discriminator value: from explicit mapping if present, else by-name.
            string? discValue = null;
            if (disc.Mapping is not null)
            {
                foreach (var kv in disc.Mapping)
                {
                    if (string.Equals(kv.Value, branch.Ref, StringComparison.Ordinal))
                    {
                        discValue = kv.Key;
                        break;
                    }
                }
            }
            discValue ??= ShortNameFromRef(branch.Ref);

            branches.Add(new PolymorphicBranch
            {
                DiscriminatorValue = discValue,
                TypeName = typeName,
            });
        }

        polymorphicBranchTypeNames[name] = branchTypeNames;

        // A polymorphic base can ALSO declare its own properties + allOf inheritance — share the
        // shape collector with TryBuildAllOfDescriptor. If allOf has an unsupported shape we fall
        // back to an empty abstract shell rather than failing, so the polymorphic dispatch still
        // works even on schemas we can't fully model statically.
        string? baseName = null;
        List<PropertyDescriptor> properties = [];
        TypeRef? additional = null;
        bool denied = false;
        if (!TryComposeObjectShape(name, schema, out baseName, out properties, out additional, out denied))
        {
            baseName = null;
            properties = [];
            additional = null;
            denied = false;
        }

        descriptor = new ObjectTypeDescriptor
        {
            Name = name,
            Style = StyleFor(name),
            SourcePointer = schema.Pointer,
            Description = schema.Description,
            Deprecated = schema.Deprecated,
            IsAbstract = true,
            BaseTypeName = baseName,
            Properties = properties,
            AdditionalProperties = additional,
            AdditionalPropertiesDenied = denied,
            Polymorphic = new PolymorphicInfo
            {
                DiscriminatorJsonName = disc.PropertyName,
                Branches = branches,
            },
        };
        return true;
    }

    static string ShortNameFromRef(string refString)
    {
        var slash = refString.LastIndexOf('/');
        return slash < 0 ? refString : refString.Substring(slash + 1);
    }

    EnumTypeDescriptor BuildEnumDescriptor(string name, SchemaNode schema, List<string> values)
    {
        var siblings = new HashSet<string>(StringComparer.Ordinal);
        var members = new List<EnumMember>(values.Count);
        foreach (var v in values)
        {
            var memberName = NameFactory.MakeUniquePropertyName(v, siblings);
            members.Add(new EnumMember { Name = memberName, JsonValue = v });
        }
        return new EnumTypeDescriptor
        {
            Name = name,
            SourcePointer = schema.Pointer,
            Description = schema.Description,
            Deprecated = schema.Deprecated,
            Underlying = PrimitiveKind.String,
            Members = members,
        };
    }

    (TypeRef? Additional, bool Denied) ResolveAdditionalProperties(SchemaNode schema, string contextHint)
    {
        if (schema.AdditionalProperties is null) return (null, false);
        if (schema.AdditionalProperties.Kind == SchemaNodeKind.AlwaysTrue) return (TypeRef.Any.Instance, false);
        if (schema.AdditionalProperties.Kind == SchemaNodeKind.AlwaysFalse) return (null, true);
        var (inner, _) = BuildPropertyTypeRef(contextHint, "AdditionalProperty", schema.AdditionalProperties);
        return (inner, false);
    }

    (TypeRef Ref, bool HasNull) BuildPropertyTypeRef(string parentName, string jsonName, SchemaNode schema)
    {
        var contextHint = parentName + NameFactory.ToTypeIdentifier(jsonName);
        var typeRef = BuildTypeRef(schema, contextHint, out var hasNull);
        return (MaterializeAny(typeRef), hasNull);
    }

    // ---------------------------------------------------------------------------------------------
    // Recursive walker turning a SchemaNode into a TypeRef. Inline objects are materialised as
    // brand-new descriptors with synthesised names and recorded in `descriptors`.
    // ---------------------------------------------------------------------------------------------

    TypeRef BuildTypeRef(SchemaNode schema, string contextHint)
        => BuildTypeRef(schema, contextHint, out _);

    TypeRef BuildTypeRef(SchemaNode schema, string contextHint, out bool hasNull)
    {
        if (schema.AllOf.Count == 0) return ResolveTypeRef(schema, contextHint, out hasNull);
        if (activeCompositions.TryGetValue(schema, out var existing))
        {
            hasNull = existing is TypeRef.Nullable;
            return existing ?? throw new SchemaLoadException("Recursive composition needs a named type.", schema.Pointer);
        }
        activeCompositions.Add(schema, null);
        var result = ResolveTypeRef(schema, contextHint, out hasNull);
        activeCompositions.Remove(schema);
        return result;
    }

    TypeRef ResolveTypeRef(SchemaNode original, string contextHint, out bool hasNull)
    {
        hasNull = false;
        var schema = composition.Normalize(original);

        if (schema.Kind == SchemaNodeKind.AlwaysTrue) return TypeRef.Any.Instance;
        if (schema.Kind == SchemaNodeKind.AlwaysFalse) return new TypeRef.Unsupported("schema=false");

        if (schema.Ref is not null)
        {
            if (TryResolveAlias(schema.Ref, out var aliasRef)) return aliasRef;
            var name = refs.ResolveToName(schema.Ref, schema.Pointer);
            return new TypeRef.Named(name);
        }

        if (schema.AnyOf.Count > 0)
        {
            var unionName = MakeTypeName(contextHint, schema);
            if (!refs.TryResolve(schema.Pointer, out _)) refs.Register(schema.Pointer, unionName);
            if (original.AllOf.Count != 0) activeCompositions[original] = new TypeRef.Named(unionName);
            descriptors[unionName] = BuildUnionDescriptor(unionName, schema);
            return new TypeRef.Named(unionName);
        }

        if (schema.OneOf.Count != 0 && schema.Discriminator != null)
        {
            var name = names.MakeUniqueTypeName(contextHint);
            if (TryBuildPolymorphicDescriptor(name, schema, out var descriptor))
            {
                descriptors[name] = descriptor;
                return new TypeRef.Named(name);
            }
        }

        if (IsStringEnum(schema, out var enumValues))
        {
            var enumName = names.MakeUniqueTypeName(contextHint);
            if (!refs.TryResolve(schema.Pointer, out _)) refs.Register(schema.Pointer, enumName);
            descriptors[enumName] = BuildEnumDescriptor(enumName, schema, enumValues);
            return new TypeRef.Named(enumName);
        }

        if (TryDetectUnsupported(schema, out var reason)) return new TypeRef.Unsupported(reason);

        // Strip "null" out of the type set — it becomes a Nullable wrapper.
        var types = schema.Types;
        if (types.Count > 0 && types.Contains(JsonSchemaType.Null))
        {
            hasNull = true;
            var withoutNull = new List<JsonSchemaType>(types.Count - 1);
            foreach (var t in types)
            {
                if (t != JsonSchemaType.Null) withoutNull.Add(t);
            }
            types = withoutNull;
        }

        // Determine the dominant type. Schemas without an explicit type but with `properties` are
        // implicitly objects; with `items` they're implicitly arrays.
        var dominant = ResolveDominantType(schema, types);

        TypeRef result = dominant switch
        {
            JsonSchemaType.String  => MapStringPrimitive(schema),
            JsonSchemaType.Integer => MapIntegerPrimitive(schema),
            JsonSchemaType.Number  => MapNumberPrimitive(schema),
            JsonSchemaType.Boolean => TypeRef.PrimitiveBoolean,
            JsonSchemaType.Array   => BuildArrayRef(schema, contextHint),
            JsonSchemaType.Object  => BuildObjectRef(schema, contextHint, original, hasNull),
            _ => TypeRef.Any.Instance,
        };

        return hasNull ? TypeRef.MakeNullable(result) : result;
    }

    TypeRef BuildArrayRef(SchemaNode schema, string contextHint)
    {
        var elementHint = contextHint + "Item";
        var element = schema.Items is null
            ? TypeRef.Any.Instance
            : BuildTypeRef(schema.Items, elementHint);
        return new TypeRef.Array(element);
    }

    TypeRef BuildObjectRef(SchemaNode schema, string contextHint, SchemaNode original, bool hasNull)
    {
        // Empty object → dictionary-style payload if additionalProperties is set, else "any".
        if (schema.Properties.Count == 0 && schema.AdditionalProperties is { Kind: not SchemaNodeKind.AlwaysFalse })
        {
            var (addl, _) = ResolveAdditionalProperties(schema, contextHint);
            return addl is null ? TypeRef.Any.Instance : new TypeRef.Dictionary(addl);
        }

        if (schema.Properties.Count == 0 && schema.AdditionalProperties == null) return TypeRef.Any.Instance;

        // Inline object → mint a new named descriptor and refer to it.
        var inlineName = names.MakeUniqueTypeName(contextHint);
        if (!refs.TryResolve(schema.Pointer, out _)) refs.Register(schema.Pointer, inlineName);
        if (original.AllOf.Count != 0)
        {
            var reference = new TypeRef.Named(inlineName);
            activeCompositions[original] = hasNull ? TypeRef.MakeNullable(reference) : reference;
        }
        descriptors[inlineName] = BuildObjectDescriptor(inlineName, schema);
        return new TypeRef.Named(inlineName);
    }

    // ---------------------------------------------------------------------------------------------
    // Static helpers.
    // ---------------------------------------------------------------------------------------------

    static JsonSchemaType? ResolveDominantType(SchemaNode schema, IReadOnlyList<JsonSchemaType> types)
    {
        if (types.Count == 1) return types[0];
        if (types.Count > 1) return JsonSchemaType.Object; // multi-type unions land as objects/any below

        if (schema.Properties.Count > 0 || schema.AdditionalProperties is not null) return JsonSchemaType.Object;
        if (schema.Items is not null) return JsonSchemaType.Array;
        return null; // no type → Any
    }

    static TypeRef MapStringPrimitive(SchemaNode schema) => schema.Format switch
    {
        "date-time"              => TypeRef.PrimitiveDateTimeOffset,
        "date"                   => TypeRef.PrimitiveDateOnly,
        "time"                   => TypeRef.PrimitiveTimeOnly,
        "duration"               => TypeRef.PrimitiveTimeSpan,
        "uuid"                   => TypeRef.PrimitiveGuid,
        "uri" or "uri-reference" => TypeRef.PrimitiveUri,
        // OpenAPI: a string + byte/binary is a base64-encoded byte array (or raw binary, which in
        // JSON is still base64 in practice).
        "byte" or "binary"       => TypeRef.PrimitiveByteArray,
        _                        => TypeRef.PrimitiveString,
    };

    static TypeRef MapIntegerPrimitive(SchemaNode schema) => schema.Format switch
    {
        "int8"            => TypeRef.PrimitiveSByte,
        // OpenAPI's `byte`/`uint8` integer format is uint8 — distinct from `string + format:byte`
        // (base64), which is resolved separately in MapStringPrimitive.
        "uint8" or "byte" => TypeRef.PrimitiveByte,
        "int16"           => TypeRef.PrimitiveInt16,
        "uint16"          => TypeRef.PrimitiveUInt16,
        "int32"           => TypeRef.PrimitiveInt32,
        "uint32"          => TypeRef.PrimitiveUInt32,
        "uint64"          => TypeRef.PrimitiveUInt64,
        _                 => TypeRef.PrimitiveInt64,
    };

    static TypeRef MapNumberPrimitive(SchemaNode schema) => schema.Format switch
    {
        "float" or "single" => TypeRef.PrimitiveSingle,
        _ => TypeRef.PrimitiveDouble,
    };

    static bool IsObjectLike(SchemaNode schema)
    {
        if (schema.Properties.Count > 0) return true;
        if (schema.AdditionalProperties is not null) return true;
        foreach (var t in schema.Types)
        {
            if (t == JsonSchemaType.Object) return true;
        }
        return false;
    }

    static bool TryDetectUnsupported(SchemaNode schema, out string reason)
    {
        if (schema.AllOf.Count > 0) { reason = "allOf"; return true; }
        if (schema.OneOf.Count > 0) { reason = "oneOf"; return true; }
        if (schema.AnyOf.Count > 0) { reason = "anyOf"; return true; }
        if (schema.Not is not null) { reason = "not";   return true; }
        // 'const' is fine as long as we can still infer a type — the value check is deferred to a later pass.
        if (schema.Const is not null && schema.Types.Count == 0)
        {
            reason = "const without a type hint";
            return true;
        }
        if (schema.Enum is not null && !IsAllStringEnum(schema.Enum))
        {
            reason = "non-string enum";
            return true;
        }
        reason = string.Empty;
        return false;
    }

    static bool IsAllStringEnum(IReadOnlyList<JsonValue> values)
    {
        foreach (var v in values)
        {
            if (v is not JsonValue.String) return false;
        }
        return true;
    }

    /// <summary>
    /// Look up the primitive alias map by the literal <c>$ref</c> string (which equals the
    /// referenced pointer). Returns true when the reference points at a renamed primitive.
    /// </summary>
    bool TryResolveAlias(string refString, out TypeRef aliasRef) =>
        primitiveAliases.TryGetValue(refString, out aliasRef!);

    /// <summary>
    /// Allocate a C# property name for <paramref name="jsonName"/> inside type
    /// <paramref name="typeName"/>. Properties that would shadow the enclosing type get a
    /// <c>Value</c> suffix (e.g. <c>Checksum.checksum</c> -> <c>Checksum.ChecksumValue</c>); any
    /// remaining collisions inside <paramref name="siblings"/> get a numeric suffix.
    /// </summary>
    static string ResolvePropertyName(string typeName, string jsonName, ISet<string> siblings)
    {
        var candidate = NameFactory.ToPropertyIdentifier(jsonName);
        if (string.Equals(candidate, typeName, StringComparison.Ordinal))
        {
            candidate += "Value";
        }
        return NameFactory.MakeUniquePropertyName(candidate, siblings);
    }

    /// <summary>
    /// Walk <paramref name="obj"/>'s inheritance chain (base first), yielding every property in order.
    /// </summary>
    IEnumerable<PropertyDescriptor> WalkInheritedProperties(ObjectTypeDescriptor obj)
    {
        // Collect base-first by recursing into the base, then yielding own.
        if (obj.BaseTypeName is not null
            && descriptors.TryGetValue(obj.BaseTypeName, out var b)
            && b is ObjectTypeDescriptor baseObj)
        {
            foreach (var bp in WalkInheritedProperties(baseObj)) yield return bp;
        }
        foreach (var p in obj.Properties) yield return p;
    }

    /// <summary>
    /// True when <paramref name="schema"/> is just a primitive (string / integer / boolean) wrapped
    /// in a $defs entry — no properties, no allOf/oneOf, no composition. <c>_enum</c>-only DAP
    /// definitions land here too because we don't currently materialise open enums.
    /// </summary>
    static bool TryClassifyAsPrimitiveAlias(SchemaNode schema, out TypeRef aliasRef)
    {
        aliasRef = null!;
        if (schema.Ref is not null) return false;
        if (schema.Properties.Count > 0) return false;
        if (schema.AdditionalProperties is not null) return false;
        if (schema.AllOf.Count > 0 || schema.OneOf.Count > 0 || schema.AnyOf.Count > 0 || schema.Not is not null) return false;
        if (schema.Items is not null) return false;
        // Closed string enums are real types — only escape here for plain primitives / _enum-only defs.
        if (schema.Enum is not null && schema.Enum.Count > 0) return false;

        if (schema.Types.Count != 1) return false;
        aliasRef = schema.Types[0] switch
        {
            JsonSchemaType.String  => MapStringPrimitive(schema),
            JsonSchemaType.Integer => MapIntegerPrimitive(schema),
            JsonSchemaType.Number  => MapNumberPrimitive(schema),
            JsonSchemaType.Boolean => TypeRef.PrimitiveBoolean,
            _ => null!,
        };
        return aliasRef is not null;
    }

    /// <summary>
    /// True only for a closed string enum with two or more members. Single-member "enums" are
    /// effectively a <c>const</c> constraint (DAP uses them on discriminator fields) — we treat
    /// those as plain strings so subclass shadowing of inherited properties stays type-compatible.
    /// </summary>
    static bool IsStringEnum(SchemaNode schema, out List<string> values)
    {
        values = [];
        if (schema.Enum is null || schema.Enum.Count < 2) return false;
        var collected = new List<string>(schema.Enum.Count);
        foreach (var v in schema.Enum)
        {
            if (v is JsonValue.String s) collected.Add(s.Value);
            else return false;
        }
        values = collected;
        return true;
    }
}
