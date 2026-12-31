using System.Text;
using NoJsonSchema.Core.Ir;
using NoJsonSchema.Core.Naming;

namespace NoJsonSchema.Core.Emit;

/// <summary>
/// Emits <c>{Type}Formatter.g.cs</c> for a single <see cref="ObjectTypeDescriptor"/> —
/// the type-specific Deserialize / Serialize implementation.
/// </summary>
public static class FormatterEmitter
{
    internal readonly record struct EmitContext(TypeGraph Graph, bool IsRecord)
    {
        public bool IsUnion(string name) => Graph.Types.TryGetValue(name, out var d) && d is UnionTypeDescriptor;

        public string FormatterName(string name) => IsUnion(name) ? UnionTypeEmitter.FormatterName(name) : name + "Formatter";

        public bool IsEnum(string name) => Graph.Types.TryGetValue(name, out var d) && d is EnumTypeDescriptor;

        public bool IsStruct(string name) =>
            Graph.Types.TryGetValue(name, out var d)
                && d is ObjectTypeDescriptor obj
                && obj.Style == TypeStyle.ReadonlyRecordStruct;

        /// <summary>
        /// Graph-aware extension of <see cref="TypeExpression.IsValueType"/> — recognises named enum
        /// + struct types in addition to the primitive set. Used to decide whether a property whose
        /// declared type is <c>T?</c> needs <c>.Value</c> when forwarded to an <c>in T</c> parameter.
        /// </summary>
        public bool IsValueTypeReference(TypeRef type) => type switch
        {
            TypeRef.Nullable nu => IsValueTypeReference(nu.Inner),
            TypeRef.Named n => IsEnum(n.Name) || IsStruct(n.Name) || IsUnion(n.Name),
            _ => TypeExpression.IsValueType(type),
        };
    }

    public static string Emit(ObjectTypeDescriptor type, TypeGraph graph, GenerationOptions options)
    {
        var w = new SourceWriter();
        TypeEmitter.WriteFileHeader(w);
        w.WriteLine("using System;");
        w.WriteLine("using System.Buffers;");
        w.WriteLine();
        w.WriteLine($"namespace {options.Namespace};");
        w.WriteLine();

        var formatterName = type.Name + "Formatter";
        var ctx = new EmitContext(graph, options.TypeStyle == TypeStyle.Record);

        // The Formatter is a `static partial class` — purely a function bag. Internal-by-default so
        // it doesn't leak into the user's public surface; the Serializer is the only entry point.
        if (type.Polymorphic is not null)
        {
            using (w.Block($"static partial class {NameFactory.EscapeIfReserved(formatterName)}"))
            {
                EmitPolymorphicBody(w, type, options);
            }
            return w.ToString();
        }

        var allProps = FlattenProperties(type, graph);
        var isStruct = type.Style == TypeStyle.ReadonlyRecordStruct;

        using (w.Block($"static partial class {NameFactory.EscapeIfReserved(formatterName)}"))
        {
            EmitPropertyNameFields(w, allProps);
            w.WriteLine();

            if (isStruct || ctx.IsRecord)
            {
                EmitImmutableDeserialize(w, type);
                w.WriteLine();
                EmitImmutableReadValue(w, type, allProps, ctx);
            }
            else
            {
                EmitDeserialize(w, type, options);
                w.WriteLine();
                EmitReadInto(w, type, allProps, options, ctx);
            }
            w.WriteLine();
            if (isStruct)
            {
                EmitStructSerialize(w, type);
                w.WriteLine();
                EmitStructWriteValue(w, type, allProps, ctx);
            }
            else
            {
                EmitSerialize(w, type, options);
                w.WriteLine();
                EmitWriteValue(w, type, allProps, options, ctx);
            }
        }

        return w.ToString();
    }

    // ---------------------------------------------------------------------------------------------
    // Polymorphic dispatch: peek a discriminator field, then forward to the matching branch.
    // ---------------------------------------------------------------------------------------------

    static void EmitPolymorphicBody(SourceWriter w, ObjectTypeDescriptor type, GenerationOptions options)
    {
        var poly = type.Polymorphic!;
        var discLiteral = EncodeUtf8Literal(EscapeJsonString(poly.DiscriminatorJsonName));
        w.WriteLine($"static global::System.ReadOnlySpan<byte> DiscriminatorName => {discLiteral};");
        w.WriteLine();

        using (w.Block($"public static {type.Name} Deserialize(global::System.ReadOnlySpan<byte> utf8Json, NoJsonSerializerOptions options)"))
        {
            w.WriteLine("var tokenizer = new Utf8JsonTokenizer(utf8Json);");
            w.WriteLine("tokenizer.ReadStartObject();");
            w.WriteLine("return ReadValue(ref tokenizer, options);");
        }
        using (w.Block($"internal static {type.Name} ReadValue(ref Utf8JsonTokenizer tokenizer, NoJsonSerializerOptions options)"))
        {
            w.WriteLine($"if (!tokenizer.TryPeekDiscriminator(DiscriminatorName, out var __disc)) tokenizer.ThrowFormatException(\"Missing discriminator '{EscapeJsonString(poly.DiscriminatorJsonName)}' on " + type.Name + "\");");
            foreach (var b in poly.Branches)
            {
                var valueLiteral = EncodeUtf8Literal(b.DiscriminatorValue);
                using (w.Block($"if (__disc.SequenceEqual({valueLiteral}))"))
                {
                    if (options.TypeStyle == TypeStyle.Record)
                        w.WriteLine($"return {b.TypeName}Formatter.ReadValue(ref tokenizer, options);");
                    else
                    {
                        w.WriteLine($"var v = new {b.TypeName}();");
                        w.WriteLine($"{b.TypeName}Formatter.ReadInto(ref tokenizer, v, options);");
                        w.WriteLine("return v;");
                    }
                }
            }
            w.WriteLine("tokenizer.ThrowFormatException(\"Unknown discriminator value '\" + global::System.Text.Encoding.UTF8.GetString(__disc) + \"' on " + type.Name + "\");");
            w.WriteLine("return default!; // unreachable");
        }

        w.WriteLine();
        EmitSerialize(w, type, options);
        using (w.Block($"internal static void WriteValue(ref Utf8JsonBufferWriter w, {type.Name} value, NoJsonSerializerOptions options)"))
        {
            // Plain if-is chain — easier to read at a glance than `switch (value) { case ... }`.
            // JIT folds the type checks just as efficiently for sealed branches.
            foreach (var b in poly.Branches)
            {
                using (w.Block($"if (value is {b.TypeName} __sub_{b.TypeName})"))
                {
                    w.WriteLine($"{b.TypeName}Formatter.WriteValue(ref w, __sub_{b.TypeName}, options);");
                    w.WriteLine("return;");
                }
            }
            w.WriteLine($"throw new global::System.InvalidOperationException(\"Unknown {type.Name} subtype: \" + value!.GetType());");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Property layout: walk the base chain to produce a flat ordered list (base first, derived last).
    // ---------------------------------------------------------------------------------------------

    static IReadOnlyList<PropertyDescriptor> FlattenProperties(ObjectTypeDescriptor type, TypeGraph graph)
    {
        if (type.BaseTypeName is null) return type.Properties;

        var chain = new List<ObjectTypeDescriptor> { type };
        var current = type;
        while (current.BaseTypeName is not null
            && graph.Types.TryGetValue(current.BaseTypeName, out var b)
            && b is ObjectTypeDescriptor obj)
        {
            chain.Add(obj);
            current = obj;
        }
        chain.Reverse(); // base first

        // Walk base-first. When a derived type re-declares the same JSON property (a narrowed
        // override), keep the base's slot index but swap in the derived descriptor so the Formatter
        // emits/reads the more specific type at that position.
        var indexByJsonName = new Dictionary<string, int>(StringComparer.Ordinal);
        var ordered = new List<PropertyDescriptor>();
        foreach (var node in chain)
        {
            foreach (var p in node.Properties)
            {
                if (indexByJsonName.TryGetValue(p.JsonName, out var idx))
                {
                    ordered[idx] = p; // derived override replaces the base entry in place
                }
                else
                {
                    indexByJsonName[p.JsonName] = ordered.Count;
                    ordered.Add(p);
                }
            }
        }
        return ordered;
    }

    static void EmitPropertyNameFields(SourceWriter w, IReadOnlyList<PropertyDescriptor> properties)
    {
        foreach (var p in properties)
        {
            var literal = EncodeUtf8Literal("\"" + EscapeJsonString(p.JsonName) + "\":");
            w.WriteLine($"static global::System.ReadOnlySpan<byte> Name_{p.Name} => {literal};");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Deserialize entry points + ReadInto.
    // ---------------------------------------------------------------------------------------------

    static void EmitDeserialize(SourceWriter w, ObjectTypeDescriptor type, GenerationOptions options)
    {
        _ = options;
        using (w.Block($"public static {type.Name} Deserialize(global::System.ReadOnlySpan<byte> utf8Json, NoJsonSerializerOptions options)"))
        {
            w.WriteLine("var tokenizer = new Utf8JsonTokenizer(utf8Json);");
            w.WriteLine("tokenizer.ReadStartObject();");
            w.WriteLine($"var value = new {type.Name}();");
            w.WriteLine("ReadInto(ref tokenizer, value, options);");
            w.WriteLine("return value;");
        }
    }

    static void EmitReadInto(SourceWriter w, ObjectTypeDescriptor type, IReadOnlyList<PropertyDescriptor> properties, GenerationOptions options, EmitContext ctx)
    {
        _ = options;
        using (w.Block($"internal static void ReadInto(ref Utf8JsonTokenizer tokenizer, {type.Name} value, NoJsonSerializerOptions options)"))
        {
            if (properties.Count == 0)
            {
                using (w.Block("while (tokenizer.TryReadPropertyName(out var __name))"))
                {
                    EmitUnknownPropertyBranch(w, type);
                }
                return;
            }

            // Length-bucketed dispatch on the property name's UTF-8 byte length.
            var groups = properties
                .GroupBy(p => Encoding.UTF8.GetByteCount(p.JsonName))
                .OrderBy(g => g.Key)
                .ToList();

            using (w.Block("while (tokenizer.TryReadPropertyName(out var __name))"))
            {
                using (w.Block("switch (__name.Length)"))
                {
                    foreach (var group in groups)
                    {
                        w.WriteLine($"case {group.Key}:");
                        w.Indent();
                        EmitLengthGroup(w, group, ctx, type);
                        w.WriteLine("break;");
                        w.Outdent();
                    }

                    w.WriteLine("default:");
                    w.Indent();
                    EmitUnknownPropertyBranch(w, type);
                    w.WriteLine("break;");
                    w.Outdent();
                }
            }
        }
    }

    static void EmitLengthGroup(SourceWriter w, IGrouping<int, PropertyDescriptor> group, EmitContext ctx, ObjectTypeDescriptor type)
    {
        var first = true;
        foreach (var p in group)
        {
            var literal = EncodeUtf8Literal(EscapeJsonString(p.JsonName));
            w.WriteLine($"{(first ? "if" : "else if")} (__name.SequenceEqual({literal}))");
            using (w.BraceBlock())
            {
                EmitReadValueInto(w, p, ctx);
            }
            first = false;
        }
        w.WriteLine("else");
        using (w.BraceBlock())
        {
            EmitUnknownPropertyBranch(w, type);
        }
    }

    static void EmitUnknownPropertyBranch(SourceWriter w, ObjectTypeDescriptor type)
    {
        if (type.AdditionalPropertiesDenied)
        {
            w.WriteLine("tokenizer.ThrowFormatException(\"Unknown property '\" + global::System.Text.Encoding.UTF8.GetString(__name) + \"' on " + type.Name + " (additionalProperties:false)\");");
        }
        else
        {
            w.WriteLine("if (options.StrictExtraProperties) tokenizer.ThrowFormatException(\"Unknown property '\" + global::System.Text.Encoding.UTF8.GetString(__name) + \"'\");");
            w.WriteLine("tokenizer.MatchPenalty++;");
            w.WriteLine("tokenizer.SkipValue();");
        }
    }

    internal static void EmitReadValueInto(SourceWriter w, PropertyDescriptor p, EmitContext ctx, string? target = null)
    {
        target ??= $"value.{p.Name}";
        if (TypeEmitter.TracksPresence(p, ctx.Graph))
        {
            using (w.Block("if (tokenizer.TryReadNull())"))
                w.WriteLine($"{target} = new {TypeEmitter.RenderPropertyType(p, ctx.Graph)}(default);");
            w.WriteLine("else");
            using (w.BraceBlock()) EmitReadCoreInto(w, p.Type, p.Name, target, ctx);
        }
        else EmitReadAssignment(w, p.Type, p.Name, target, ctx, p.IsNullable || !p.IsRequired);
    }

    static void EmitReadCoreInto(SourceWriter w, TypeRef type, string suffix, string target, EmitContext ctx)
    {
        var inner = Unwrap(type);
        switch (inner)
        {
            case TypeRef.Primitive prim:
                w.WriteLine($"{target} = {ReadPrimitiveExpr(prim)};");
                break;

            case TypeRef.Named named when ctx.IsUnion(named.Name):
                w.WriteLine($"{target} = {ctx.FormatterName(named.Name)}.ReadValue(ref tokenizer, options);");
                break;
            case TypeRef.Named named when ctx.IsEnum(named.Name):
                w.WriteLine($"{target} = {ctx.FormatterName(named.Name)}.ReadValue(ref tokenizer);");
                break;

            case TypeRef.Named named when ctx.IsRecord || ctx.IsStruct(named.Name)
                || ctx.Graph.Types[named.Name] is ObjectTypeDescriptor { Polymorphic: not null }:
                w.WriteLine("tokenizer.ReadStartObject();");
                w.WriteLine($"{target} = {ctx.FormatterName(named.Name)}.ReadValue(ref tokenizer, options);");
                break;

            case TypeRef.Named named:
                w.WriteLine("tokenizer.ReadStartObject();");
                w.WriteLine($"var sub_{suffix} = new {named.Name}();");
                w.WriteLine($"{ctx.FormatterName(named.Name)}.ReadInto(ref tokenizer, sub_{suffix}, options);");
                w.WriteLine($"{target} = sub_{suffix};");
                break;

            case TypeRef.Array arr:
                EmitReadArrayBuffer(w, suffix, arr, target, ctx);
                break;

            case TypeRef.Dictionary dict:
                EmitReadDictionaryInto(w, suffix, dict, ctx, target);
                break;

            case TypeRef.Any:
                w.WriteLine("tokenizer.SkipValue();");
                w.WriteLine($"{target} = null;");
                break;

            default:
                w.WriteLine($"tokenizer.SkipValue(); // unsupported type for {suffix}");
                break;
        }
    }

    /// <summary>
    /// Read a JSON array into an exact-size <c>T[]</c> without the <c>List&lt;T&gt; + ToArray()</c>
    /// double-allocation: grow a raw array by doubling, then trim once at the end (skipping the
    /// trim copy entirely when the element count lands exactly on the capacity).
    /// </summary>
    static void EmitReadArrayBuffer(SourceWriter w, string suffix, TypeRef.Array arr, string assignTarget, EmitContext ctx)
    {
        var elementType = TypeExpression.Render(arr.Element);
        var buf = $"buf_{suffix}";
        var cnt = $"count_{suffix}";
        w.WriteLine("tokenizer.ReadStartArray();");
        w.WriteLine($"var {buf} = global::System.Array.Empty<{elementType}>();");
        w.WriteLine($"var {cnt} = 0;");
        using (w.Block($"while (!tokenizer.TryReadEndArray())"))
        {
            w.WriteLine($"if ({cnt} == {buf}.Length) global::System.Array.Resize(ref {buf}, {buf}.Length == 0 ? 4 : {buf}.Length * 2);");
            EmitReadAssignment(w, arr.Element, suffix + "Item", $"{buf}[{cnt}++]", ctx);
        }
        w.WriteLine($"if ({cnt} != {buf}.Length) global::System.Array.Resize(ref {buf}, {cnt});");
        w.WriteLine($"{assignTarget} = {buf};");
    }

    static void EmitReadAssignment(SourceWriter w, TypeRef element, string suffix, string target, EmitContext ctx, bool optional = false)
    {
        if (optional || element is TypeRef.Nullable)
        {
            using (w.Block("if (tokenizer.TryReadNull())")) w.WriteLine($"{target} = default;");
            w.WriteLine("else");
            using (w.BraceBlock()) EmitReadCoreInto(w, element, suffix, target, ctx);
        }
        else EmitReadCoreInto(w, element, suffix, target, ctx);
    }

    static void EmitReadDictionaryInto(SourceWriter w, string suffix, TypeRef.Dictionary dict, EmitContext ctx, string target)
    {
        var valueType = TypeExpression.Render(dict.Value);
        w.WriteLine("tokenizer.ReadStartObject();");
        w.WriteLine($"var dict_{suffix} = new global::System.Collections.Generic.Dictionary<string, {valueType}>();");
        using (w.Block("while (tokenizer.TryReadPropertyName(out _))"))
        {
            w.WriteLine($"var key_{suffix} = tokenizer.CurrentString();");
            EmitReadAssignment(w, dict.Value, suffix + "Value", $"dict_{suffix}[key_{suffix}]", ctx);
        }
        w.WriteLine($"{target} = dict_{suffix};");
    }

    static string ReadPrimitiveExpr(TypeRef.Primitive prim) => prim.Kind switch
    {
        PrimitiveKind.String         => "tokenizer.ReadString()",
        PrimitiveKind.SByte          => "tokenizer.ReadSByte()",
        PrimitiveKind.Byte           => "tokenizer.ReadByte()",
        PrimitiveKind.Int16          => "tokenizer.ReadInt16()",
        PrimitiveKind.UInt16         => "tokenizer.ReadUInt16()",
        PrimitiveKind.Int32          => "tokenizer.ReadInt32()",
        PrimitiveKind.UInt32         => "tokenizer.ReadUInt32()",
        PrimitiveKind.Int64          => "tokenizer.ReadInt64()",
        PrimitiveKind.UInt64         => "tokenizer.ReadUInt64()",
        PrimitiveKind.Single         => "tokenizer.ReadSingle()",
        PrimitiveKind.Double         => "tokenizer.ReadDouble()",
        PrimitiveKind.Boolean        => "tokenizer.ReadBoolean()",
        PrimitiveKind.DateTimeOffset => "tokenizer.ReadDateTimeOffset()",
        PrimitiveKind.DateOnly       => "tokenizer.ReadDateOnly()",
        PrimitiveKind.TimeOnly       => "tokenizer.ReadTimeOnly()",
        PrimitiveKind.TimeSpan       => "tokenizer.ReadTimeSpan()",
        PrimitiveKind.Guid           => "tokenizer.ReadGuid()",
        PrimitiveKind.Uri            => "tokenizer.ReadUri()",
        PrimitiveKind.ByteArray      => "tokenizer.ReadByteArray()",
        _ => "default",
    };

    // ---------------------------------------------------------------------------------------------
    // Serialize entry points + WriteValue.
    // ---------------------------------------------------------------------------------------------

    static void EmitSerialize(SourceWriter w, ObjectTypeDescriptor type, GenerationOptions options)
    {
        _ = options;
        using (w.Block($"public static void Serialize(global::System.Buffers.IBufferWriter<byte> writer, in {type.Name} value, NoJsonSerializerOptions options)"))
        {
            w.WriteLine("var w = new Utf8JsonBufferWriter(writer);");
            w.WriteLine("WriteValue(ref w, value, options);");
            w.WriteLine("w.Flush();");
        }
    }

    static void EmitWriteValue(SourceWriter w, ObjectTypeDescriptor type, IReadOnlyList<PropertyDescriptor> properties, GenerationOptions options, EmitContext ctx)
    {
        _ = options;
        using (w.Block($"internal static void WriteValue(ref Utf8JsonBufferWriter w, {type.Name} value, NoJsonSerializerOptions options)"))
        {
            w.WriteLine("w.WriteStartObject();");
            foreach (var p in properties)
            {
                EmitWriteProperty(w, p, ctx);
            }
            w.WriteLine("w.WriteEndObject();");
        }
    }

    static void EmitWriteProperty(SourceWriter w, PropertyDescriptor p, EmitContext ctx)
    {
        var inner = Unwrap(p.Type);
        var accessor = $"value.{p.Name}";
        if (TypeEmitter.TracksPresence(p, ctx.Graph))
        {
            using (w.Block($"if ({accessor}.IsSpecified)"))
            {
                w.WriteLine($"w.WritePropertyNameRaw(Name_{p.Name});");
                EmitWriteElement(w, p, TypeRef.MakeNullable(inner), ctx, accessor + ".Value", 0);
            }
        }
        else if (!p.IsRequired)
        {
            using (w.Block($"if ({accessor} is not null || !options.SkipNullProperties)"))
            {
                w.WriteLine($"w.WritePropertyNameRaw(Name_{p.Name});");
                EmitWriteElement(w, p, TypeRef.MakeNullable(inner), ctx, accessor, 0);
            }
        }
        else
        {
            w.WriteLine($"w.WritePropertyNameRaw(Name_{p.Name});");
            EmitWriteElement(w, p, p.Type, ctx, accessor, 0);
        }
    }

    internal static void EmitWriteCoreValue(SourceWriter w, PropertyDescriptor p, TypeRef inner, string accessor, bool forceUnwrap, EmitContext ctx, int depth = 0)
    {
        var read = forceUnwrap ? accessor + ".Value" : accessor;
        switch (inner)
        {
            case TypeRef.Primitive prim:
                w.WriteLine(WritePrimitiveExpr(prim, read) + ";");
                break;
            case TypeRef.Named named when ctx.IsEnum(named.Name):
                w.WriteLine($"{ctx.FormatterName(named.Name)}.WriteValue(ref w, {read});");
                break;
            case TypeRef.Named named when ctx.IsStruct(named.Name):
                {
                    // Property getters return by value, so spill into a local before passing 'in'.
                    var local = "__vo_" + p.Name;
                    w.WriteLine($"var {local} = {read};");
                    w.WriteLine($"{ctx.FormatterName(named.Name)}.WriteValue(ref w, in {local}, options);");
                    break;
                }
            case TypeRef.Named named:
                w.WriteLine($"{ctx.FormatterName(named.Name)}.WriteValue(ref w, {read}!, options);");
                break;
            case TypeRef.Array arr:
                w.WriteLine("w.WriteStartArray();");
                using (w.Block($"foreach (var item{depth} in {read}!)"))
                {
                    EmitWriteElement(w, p, arr.Element, ctx, $"item{depth}", depth + 1);
                }
                w.WriteLine("w.WriteEndArray();");
                break;
            case TypeRef.Dictionary dict:
                w.WriteLine("w.WriteStartObject();");
                using (w.Block($"foreach (var kv{depth} in {read}!)"))
                {
                    w.WriteLine($"w.WritePropertyName(kv{depth}.Key);");
                    EmitWriteElement(w, p, dict.Value, ctx, $"kv{depth}.Value", depth + 1);
                }
                w.WriteLine("w.WriteEndObject();");
                break;
            case TypeRef.Any:
                w.WriteLine("w.WriteNull(); // any-typed value not yet supported");
                break;
            default:
                w.WriteLine("w.WriteNull(); // unsupported type");
                break;
        }
    }

    static void EmitWriteElement(SourceWriter w, PropertyDescriptor p, TypeRef element, EmitContext ctx, string accessor, int depth)
    {
        if (element is TypeRef.Nullable nullable)
        {
            using (w.Block($"if ({accessor} is null)")) w.WriteLine("w.WriteNull();");
            w.WriteLine("else");
            using (w.BraceBlock())
                EmitWriteCoreValue(w, p, nullable.Inner, accessor, ctx.IsValueTypeReference(element), ctx, depth);
        }
        else EmitWriteCoreValue(w, p, element, accessor, false, ctx, depth);
    }

    static string WritePrimitiveExpr(TypeRef.Primitive prim, string accessor) => prim.Kind switch
    {
        PrimitiveKind.String         => $"w.WriteString({accessor})",
        PrimitiveKind.SByte          => $"w.WriteSByte({accessor})",
        PrimitiveKind.Byte           => $"w.WriteByte({accessor})",
        PrimitiveKind.Int16          => $"w.WriteInt16({accessor})",
        PrimitiveKind.UInt16         => $"w.WriteUInt16({accessor})",
        PrimitiveKind.Int32          => $"w.WriteInt32({accessor})",
        PrimitiveKind.UInt32         => $"w.WriteUInt32({accessor})",
        PrimitiveKind.Int64          => $"w.WriteInt64({accessor})",
        PrimitiveKind.UInt64         => $"w.WriteUInt64({accessor})",
        PrimitiveKind.Single         => $"w.WriteSingle({accessor})",
        PrimitiveKind.Double         => $"w.WriteDouble({accessor})",
        PrimitiveKind.Boolean        => $"w.WriteBoolean({accessor})",
        PrimitiveKind.DateTimeOffset => $"w.WriteDateTimeOffset({accessor})",
        PrimitiveKind.DateOnly       => $"w.WriteDateOnly({accessor})",
        PrimitiveKind.TimeOnly       => $"w.WriteTimeOnly({accessor})",
        PrimitiveKind.TimeSpan       => $"w.WriteTimeSpan({accessor})",
        PrimitiveKind.Guid           => $"w.WriteGuid({accessor})",
        PrimitiveKind.Uri            => $"w.WriteUri({accessor})",
        PrimitiveKind.ByteArray      => $"w.WriteByteArray({accessor})",
        _ => "w.WriteNull()",
    };

    internal static TypeRef Unwrap(TypeRef t) => t is TypeRef.Nullable nu ? Unwrap(nu.Inner) : t;

    // ---------------------------------------------------------------------------------------------
    // Struct path: deserialize into locals then construct via primary ctor; serialize takes 'in T'.
    // ---------------------------------------------------------------------------------------------

    static void EmitImmutableDeserialize(SourceWriter w, ObjectTypeDescriptor type)
    {
        using (w.Block($"public static {type.Name} Deserialize(global::System.ReadOnlySpan<byte> utf8Json, NoJsonSerializerOptions options)"))
        {
            w.WriteLine("var tokenizer = new Utf8JsonTokenizer(utf8Json);");
            w.WriteLine("tokenizer.ReadStartObject();");
            w.WriteLine("return ReadValue(ref tokenizer, options);");
        }
    }

    static void EmitImmutableReadValue(SourceWriter w, ObjectTypeDescriptor type, IReadOnlyList<PropertyDescriptor> properties, EmitContext ctx)
    {
        using (w.Block($"internal static {type.Name} ReadValue(ref Utf8JsonTokenizer tokenizer, NoJsonSerializerOptions options)"))
        {
            // Local variables for every property; populated in any JSON order.
            foreach (var p in properties)
            {
                var localType = TypeEmitter.RenderPropertyType(p, ctx.Graph);
                w.WriteLine($"{localType} __v_{p.Name} = default;");
            }

            if (properties.Count == 0)
            {
                using (w.Block("while (tokenizer.TryReadPropertyName(out var __name))"))
                {
                    EmitUnknownPropertyBranch(w, type);
                }
            }
            else
            {
                var groups = properties
                    .GroupBy(p => Encoding.UTF8.GetByteCount(p.JsonName))
                    .OrderBy(g => g.Key)
                    .ToList();

                using (w.Block("while (tokenizer.TryReadPropertyName(out var __name))"))
                {
                    using (w.Block("switch (__name.Length)"))
                    {
                        foreach (var group in groups)
                        {
                            w.WriteLine($"case {group.Key}:");
                            w.Indent();
                            EmitImmutableLengthGroup(w, group, ctx, type);
                            w.WriteLine("break;");
                            w.Outdent();
                        }
                        w.WriteLine("default:");
                        w.Indent();
                        EmitUnknownPropertyBranch(w, type);
                        w.WriteLine("break;");
                        w.Outdent();
                    }
                }
            }

            var isStruct = type.Style == TypeStyle.ReadonlyRecordStruct;
            var separator = isStruct ? ": " : " = ";
            var args = string.Join(", ", properties.Select(p => $"{NameFactory.EscapeIfReserved(p.Name)}{separator}__v_{p.Name}"));
            w.WriteLine(isStruct ? $"return new {type.Name}({args});" : $"return new {type.Name} {{ {args} }};");
        }
    }

    static void EmitImmutableLengthGroup(SourceWriter w, IGrouping<int, PropertyDescriptor> group, EmitContext ctx, ObjectTypeDescriptor type)
    {
        var first = true;
        foreach (var p in group)
        {
            var literal = EncodeUtf8Literal(EscapeJsonString(p.JsonName));
            w.WriteLine($"{(first ? "if" : "else if")} (__name.SequenceEqual({literal}))");
            using (w.BraceBlock())
            {
                EmitReadValueInto(w, p, ctx, $"__v_{p.Name}");
            }
            first = false;
        }
        w.WriteLine("else");
        using (w.BraceBlock())
        {
            EmitUnknownPropertyBranch(w, type);
        }
    }

    static void EmitStructSerialize(SourceWriter w, ObjectTypeDescriptor type)
    {
        using (w.Block($"public static void Serialize(global::System.Buffers.IBufferWriter<byte> writer, in {type.Name} value, NoJsonSerializerOptions options)"))
        {
            w.WriteLine("var w = new Utf8JsonBufferWriter(writer);");
            w.WriteLine("WriteValue(ref w, in value, options);");
            w.WriteLine("w.Flush();");
        }
    }

    static void EmitStructWriteValue(SourceWriter w, ObjectTypeDescriptor type, IReadOnlyList<PropertyDescriptor> properties, EmitContext ctx)
    {
        using (w.Block($"internal static void WriteValue(ref Utf8JsonBufferWriter w, in {type.Name} value, NoJsonSerializerOptions options)"))
        {
            w.WriteLine("w.WriteStartObject();");
            foreach (var p in properties)
            {
                EmitWriteProperty(w, p, ctx);
            }
            w.WriteLine("w.WriteEndObject();");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // String helpers.
    // ---------------------------------------------------------------------------------------------

    static string EscapeJsonString(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                case '"':  sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                default:   sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Renders <paramref name="rawAscii"/> as a C# UTF-8 string literal (e.g. <c>"foo"u8</c>).
    /// All characters must already be safe (the caller is responsible for JSON-escaping).
    /// </summary>
    internal static string EncodeUtf8Literal(string rawAscii)
    {
        var sb = new StringBuilder(rawAscii.Length + 4);
        sb.Append('"');
        foreach (var c in rawAscii)
        {
            switch (c)
            {
                case '"':  sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("X4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append("\"u8");
        return sb.ToString();
    }
}
