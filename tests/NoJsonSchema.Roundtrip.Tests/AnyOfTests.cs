using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NoJsonSchema.Core;
using NoJsonSchema.Core.Schema;
using Xunit;

namespace NoJsonSchema.Roundtrip.Tests;

public class AnyOfTests
{
    const string Schema = """
        {"$defs": {
          "Choice": {"anyOf": [{"type":"integer"}, {"type":"string"}, {"type":"null"}, {"type":"number"}]},
          "Cat": {"type":"object", "properties":{"meow":{"type":"boolean"}}, "required":["meow"]},
          "Dog": {"type":"object", "properties":{"bark":{"type":"boolean"}}, "required":["bark"]},
          "Pet": {"anyOf":[{"$ref":"#/$defs/Cat"}, {"$ref":"#/$defs/Dog"}]},
          "Envelope": {"type":"object", "properties":{
            "choice":{"$ref":"#/$defs/Choice"},
            "inline":{"anyOf":[{"type":"string"},{"type":"boolean"}]},
            "choices":{"type":"array","items":{"$ref":"#/$defs/Choice"}},
            "map":{"type":"object","additionalProperties":{"$ref":"#/$defs/Choice"}}
          }}
        }}
        """;

    static Assembly Compile(string schema = Schema, GenerationOptions? options = null)
    {
        var result = new GeneratorPipeline().Generate(
            schema,
            options ?? new GenerationOptions { Namespace = "AnyOf", UseUnion = false }
        );
        var parse = new CSharpParseOptions(
            LanguageVersion.Latest,
            preprocessorSymbols:
            [
                "NET5_0_OR_GREATER",
                "NET6_0_OR_GREATER",
                "NET7_0_OR_GREATER",
                "NET8_0_OR_GREATER",
            ]
        );
        var trees = result.Files.Select(f => CSharpSyntaxTree.ParseText(f.SourceText, parse));
        var refs = AppDomain
            .CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location));
        var compilation = CSharpCompilation.Create(
            "AnyOf_" + Guid.NewGuid().ToString("N"),
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(
            emit.Success,
            string.Join("\n", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
        );
        return Assembly.Load(stream.ToArray());
    }

    static object Read(Assembly assembly, string name, string json)
    {
        var type = assembly.GetType("AnyOf." + name)!;
        var method = assembly
            .GetType("AnyOf.AnyOfSerializer")!
            .GetMethods()
            .Single(m =>
                m.Name == "Deserialize" && m.GetParameters()[0].ParameterType == typeof(byte[])
            );
        return method.MakeGenericMethod(type).Invoke(null, [Encoding.UTF8.GetBytes(json), null])!;
    }

    static string Write(Assembly assembly, string name, object value) =>
        Encoding.UTF8.GetString(
            (byte[])
                assembly
                    .GetType("AnyOf.AnyOfSerializer")!
                    .GetMethod("SerializeToUtf8Bytes")!
                    .MakeGenericMethod(assembly.GetType("AnyOf." + name)!)
                    .Invoke(null, [value, null])!
        );

    [Fact]
    public void Storage_UsesTypedValueFieldsAndOneReferenceSlot()
    {
        var assembly = Compile();
        var choice = assembly.GetType("AnyOf.Choice")!;
        var fields = choice.GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.Single(fields, f => !f.FieldType.IsValueType);
        Assert.Contains(fields, f => f.FieldType == typeof(long));
        Assert.Contains(fields, f => f.FieldType == typeof(double));
        var pet = assembly.GetType("AnyOf.Pet")!;
        Assert.Single(pet.GetFields(BindingFlags.Instance | BindingFlags.NonPublic), f => !f.FieldType.IsValueType);
        Assert.Null(assembly.GetType("AnyOf.ChoiceCase1"));

        var value = Read(assembly, "Choice", "42");
        object?[] arguments = [0L];
        Assert.Equal(true, choice.GetMethod("TryGetValue", [typeof(long).MakeByRefType()])!.Invoke(value, arguments));
        Assert.Equal(42L, arguments[0]);
        Assert.Equal(true, choice.GetProperty("HasValue")!.GetValue(value));
        Assert.DoesNotContain(choice.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly),
            member => member.Name.Contains("Case", StringComparison.Ordinal));
        Assert.Null(assembly.GetType("AnyOf.ChoiceFormatter"));
        var empty = Activator.CreateInstance(choice)!;
        Assert.Equal(false, choice.GetProperty("HasValue")!.GetValue(empty));
        Assert.Throws<TargetInvocationException>(() => Write(assembly, "Choice", empty));
    }

    [Fact]
    public void DuplicateClrTypes_ExposeOneTypedConstructor()
    {
        const string schema = """{"$defs":{"Choice":{"anyOf":[{"type":"integer"},{"type":"integer"}]}}}""";
        var assembly = Compile(schema);
        var choice = assembly.GetType("AnyOf.Choice")!;
        Assert.Single(choice.GetConstructors());
        var value = Activator.CreateInstance(choice, [42L])!;
        Assert.Equal(42L, choice.GetProperty("Value")!.GetValue(value));
        Assert.Equal("42", Write(assembly, "Choice", value));
        Assert.Equal("42", Write(assembly, "Choice", Read(assembly, "Choice", "42")));
    }

    [Fact]
    public void ValueProperty_PreservesPayloadTypeForNumericOnlyChoices()
    {
        const string schema = """{"$defs":{"Choice":{"anyOf":[{"type":"integer"},{"type":"number"}]}}}""";
        var assembly = Compile(schema);
        var integer = Read(assembly, "Choice", "42");
        Assert.IsType<long>(integer.GetType().GetProperty("Value")!.GetValue(integer));
        var number = Read(assembly, "Choice", "1.5");
        Assert.IsType<double>(number.GetType().GetProperty("Value")!.GetValue(number));
    }

    [Fact]
    public void ValueObjectAndEnumCases_StayInTypedFields()
    {
        const string schema = """
            {"$defs":{
              "Point":{"type":"object","properties":{"x":{"type":"integer"}},"required":["x"]},
              "Color":{"type":"string","enum":["red","blue"]},
              "Choice":{"anyOf":[{"$ref":"#/$defs/Point"},{"$ref":"#/$defs/Color"}]}
            }}
            """;
        var assembly = Compile(schema, new GenerationOptions
        {
            Namespace = "AnyOf", UseUnion = false, ValueObjectTypes = ["Point"],
        });
        var fields = assembly.GetType("AnyOf.Choice")!.GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.All(fields, f => Assert.True(f.FieldType.IsValueType));
        Assert.Equal("{\"x\":42}", Write(assembly, "Choice", Read(assembly, "Choice", "{\"x\":42}")));
        Assert.Equal("\"blue\"", Write(assembly, "Choice", Read(assembly, "Choice", "\"blue\"")));
    }

    [Fact]
    public void StructContainer_RoundTripsOptionalUnionProperties()
    {
        var assembly = Compile(Schema, new GenerationOptions
        {
            Namespace = "AnyOf", UseUnion = false, ValueObjectTypes = ["Envelope"],
        });
        const string json = "{\"choice\":42,\"inline\":true,\"choices\":[42],\"map\":{\"a\":42}}";
        Assert.Equal(json, Write(assembly, "Envelope", Read(assembly, "Envelope", json)));
    }

    [Theory]
    [InlineData("42", typeof(long))]
    [InlineData("\"hello\"", typeof(string))]
    [InlineData("null", null)]
    [InlineData("1.5", typeof(double))]
    public void Scalars_ChooseFirstMatchingBranch_AndRoundTrip(string json, Type? payloadType)
    {
        var assembly = Compile();
        var value = Read(assembly, "Choice", json);
        Assert.True(value.GetType().IsValueType);
        Assert.Equal(payloadType, value.GetType().GetProperty("Value")!.GetValue(value)?.GetType());
        Assert.Equal(json, Write(assembly, "Choice", value));
    }

    [Fact]
    public void Objects_RestoreTokenizerAfterTypeMismatch()
    {
        var assembly = Compile();
        var value = Read(assembly, "Pet", "{\"meow\":\"invalid\",\"bark\":true}");
        Assert.Equal("AnyOf.Dog", value.GetType().GetProperty("Value")!.GetValue(value)!.GetType().FullName);
        Assert.Equal("{\"bark\":true}", Write(assembly, "Pet", value));
        var empty = Read(assembly, "Pet", "{}");
        Assert.Equal("AnyOf.Cat", empty.GetType().GetProperty("Value")!.GetValue(empty)!.GetType().FullName);
        Assert.Equal("{\"meow\":false}", Write(assembly, "Pet", empty));
    }

    [Fact]
    public void Inline_ArrayAndDictionary_UseUnionFormatters()
    {
        var assembly = Compile();
        const string json =
            "{\"choice\":42,\"inline\":true,\"choices\":[42,\"hello\",null],\"map\":{\"key\":\"value\"}}";
        Assert.Equal(json, Write(assembly, "Envelope", Read(assembly, "Envelope", json)));
    }

    [Theory]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("42 false")]
    public void NoMatchOrTrailingInput_Throws(string json)
    {
        var error = Assert.Throws<TargetInvocationException>(() => Read(Compile(), "Choice", json));
        Assert.Equal("NoJsonFormatException", error.InnerException!.GetType().Name);
    }

    [Theory]
    [InlineData(
        """{"$defs":{"Choice":{"anyOf":[{"type":["integer","null"]},{"type":"string"}]}}}""",
        "null"
    )]
    [InlineData("""{"$defs":{"Choice":{"anyOf":[{"type":"null"}]}}}""", "null")]
    [InlineData("""{"$defs":{"Choice":{"anyOf":[{"type":"integer"},{"type":["integer","null"]}]}}}""", "null")]
    [InlineData("""{"$defs":{"Choice":{"anyOf":[{"type":"integer","format":"int32"},{"type":"null"}]}}}""", "42")]

    [InlineData(
        """{"$defs":{"Choice":{"anyOf":[{"type":["object","null"],"properties":{"x":{"type":"string"}},"required":["x"]},{"type":"string"}]}}}""",
        "null"
    )]
    [InlineData(
        """{"$defs":{"Choice":{"anyOf":[{"type":"array","items":{"type":"integer"}},{"type":"string"}]}}}""",
        "[1,2]"
    )]
    [InlineData(
        """{"$defs":{"Choice":{"anyOf":[{"type":"object","additionalProperties":{"type":"integer"}},{"type":"string"}]}}}""",
        "{\"a\":1}"
    )]
    public void NullableAndCollectionCases_RoundTrip(string schema, string json)
    {
        var assembly = Compile(schema);
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void NonConsumingRecursiveAlternatives_AreRejected()
    {
        Assert.Throws<SchemaLoadException>(() =>
            new GeneratorPipeline().Generate(
                """{"$defs":{"Choice":{"anyOf":[{"$ref":"#/$defs/Choice"},{"type":"string"}]}}}""",
                new GenerationOptions()
            )
        );
    }

    [Fact]
    public void ObjectRecursion_ConsumesInputAndRoundTrips()
    {
        const string schema = """
            {"$defs":{
              "Choice":{"anyOf":[{"type":"integer"},{"$ref":"#/$defs/Node"}]},
              "Node":{"type":"object","properties":{"child":{"$ref":"#/$defs/Choice"}},"required":["child"]}
            }}
            """;
        var assembly = Compile(schema);
        const string json = "{\"child\":{\"child\":42}}";
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedMissingRequired_UsesExistingReaderDefaults(bool valueObjects)
    {
        const string schema = """
            {"$defs":{
              "AX":{"type":"object","properties":{"x":{"type":"integer"}},"required":["x"]},
              "BY":{"type":"object","properties":{"y":{"type":"integer"}},"required":["y"]},
              "A":{"type":"object","properties":{"a":{"$ref":"#/$defs/AX"}},"required":["a"]},
              "B":{"type":"object","properties":{"a":{"$ref":"#/$defs/BY"}},"required":["a"]},
              "Choice":{"anyOf":[{"$ref":"#/$defs/A"},{"$ref":"#/$defs/B"}]}
            }}
            """;
        var assembly = Compile(schema, new GenerationOptions
        {
            Namespace = "AnyOf", UseUnion = false,
            ValueObjectTypes = valueObjects ? ["AX", "BY", "A", "B"] : [],
        });
        var value = Read(assembly, "Choice", "{\"a\":{}}");
        Assert.Equal("{\"a\":{\"x\":0}}", Write(assembly, "Choice", value));
    }

    [Theory]
    [InlineData("array", "[{}]", "[{\"x\":0}]")]
    [InlineData("dictionary", "{\"key\":{}}", "{\"key\":{\"x\":0}}")]
    public void CollectionElements_UseExistingReaderDefaults(string kind, string json, string expected)
    {
        var a = kind == "array" ? "\"type\":\"array\",\"items\"" : "\"type\":\"object\",\"additionalProperties\"";
        var schema = """
            {"$defs":{
              "AX":{"type":"object","properties":{"x":{"type":"integer"}},"required":["x"]},
              "BY":{"type":"object","properties":{"y":{"type":"integer"}},"required":["y"]},
              "Choice":{"anyOf":[{PAYLOAD:{"$ref":"#/$defs/AX"}},{PAYLOAD:{"$ref":"#/$defs/BY"}}]}
            }}
            """.Replace("PAYLOAD", a);
        var assembly = Compile(schema);
        Assert.Equal(expected, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Theory]
    [InlineData("Value")]
    [InlineData("HasValue")]
    [InlineData("TryGetValue")]
    [InlineData("FromCase1")]
    public void UnionNames_DoNotCollideWithMembers(string name)
    {
        var schema = """
            {"$defs":{
              "NAME":{"anyOf":[{"type":"integer"},{"type":"string"}]},
              "Envelope":{"type":"object","properties":{"item":{"$ref":"#/$defs/NAME"}},"required":["item"]}
            }}
            """.Replace("NAME", name);
        var assembly = Compile(schema, new GenerationOptions { Namespace = "AnyOf", UseUnion = false, IncludedTypes = ["Envelope"] });
        Assert.Equal("{\"item\":42}", Write(assembly, "Envelope", Read(assembly, "Envelope", "{\"item\":42}")));
        var included = new GeneratorPipeline().Generate(schema, new GenerationOptions { IncludedTypes = [name] });
        Assert.Contains(included.Files, f => f.FileName == name + "Union.g.cs");
    }

    [Fact]
    public void TokenDispatch_SkipsUnrelatedBranchesWithoutExceptionAllocations()
    {
        long Measure(string branches)
        {
            var schema = "{\"$defs\":{\"Choice\":{\"anyOf\":[" + branches + "]}}}";
            var assembly = Compile(schema);
            var method = assembly.GetType("AnyOf.AnyOfSerializer")!.GetMethods()
                .Single(m => m.Name == "Deserialize" && m.GetParameters()[0].ParameterType == typeof(byte[]))
                .MakeGenericMethod(assembly.GetType("AnyOf.Choice")!);
            object?[] arguments = [Encoding.UTF8.GetBytes("42"), null];
            for (var i = 0; i < 256; i++) method.Invoke(null, arguments);
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++) method.Invoke(null, arguments);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        var numericFirst = Measure("{\"type\":\"integer\"},{\"type\":\"string\"}");
        var stringFirst = Measure("{\"type\":\"string\"},{\"type\":\"integer\"}");
        Assert.True(stringFirst <= numericFirst + 1024, $"First: {numericFirst}; fallback: {stringFirst}");
    }

    [Fact]
    public void Readers_DoNotExposeRequiredValidationOptions()
    {
        var assembly = Compile();
        var tokenizer = assembly.GetType("AnyOf.Utf8JsonTokenizer")!;
        Assert.Null(tokenizer.GetProperty("ValidateRequiredProperties", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));
        var reader = assembly.GetType("AnyOf.CatFormatter")!.GetMethod("ReadInto", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.DoesNotContain(reader.GetParameters(), parameter => parameter.ParameterType == typeof(bool));
    }

    [Fact]
    public void UnionAndPlainObjects_UseTheSamePermissiveReader()
    {
        const string schema = """
            {"$defs":{
              "AX":{"type":"object","properties":{"x":{"type":"integer"}},"required":["x"]},
              "Choice":{"anyOf":[{"$ref":"#/$defs/AX"},{"type":"string"}]},
              "Envelope":{"type":"object","properties":{"choice":{"$ref":"#/$defs/Choice"},"plain":{"$ref":"#/$defs/AX"}}}
            }}
            """;
        var assembly = Compile(schema);
        var value = Read(assembly, "Envelope", "{\"choice\":{},\"plain\":{}}");
        Assert.Equal("{\"choice\":{\"x\":0},\"plain\":{\"x\":0}}", Write(assembly, "Envelope", value));
    }

    [Theory]
    [InlineData("42")]
    [InlineData("true")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public void NestedUnions_DispatchAllReachableTokenKinds(string json)
    {
        const string schema = """
            {"$defs":{
              "A":{"anyOf":[{"type":"string"},{"type":"integer"}]},
              "B":{"anyOf":[{"$ref":"#/$defs/A"},{"type":"boolean"}]},
              "Choice":{"anyOf":[{"$ref":"#/$defs/B"},{"type":"null"}]}
            }}
            """;
        var assembly = Compile(schema);
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void RenamedUnion_KeepsReferencesAndOriginalIncludeNameWhenSuffixIsTaken()
    {
        const string schema = """
            {"$defs":{
              "ValueUnion":{"type":"object","properties":{"other":{"type":"string"}}},
              "Value":{"anyOf":[{"type":"integer"},{"type":"string"}]},
              "Envelope":{"type":"object","properties":{"value":{"$ref":"#/$defs/Value"}},"required":["value"]}
            }}
            """;
        var assembly = Compile(schema);
        Assert.Equal("{\"value\":42}", Write(assembly, "Envelope", Read(assembly, "Envelope", "{\"value\":42}")));
        var result = new GeneratorPipeline().Generate(schema, new GenerationOptions { IncludedTypes = ["Value"] });
        Assert.Contains(result.Files, f => f.FileName == "ValueUnion2.g.cs");
        Assert.DoesNotContain(result.Files, f => f.FileName == "ValueUnion.g.cs");
    }

    [Fact]
    public void NestedAnyOf_WithSingleReferenceAllOf_RoundTripsAndIncludesDependencies()
    {
        const string schema = """
            {"$defs":{
              "AgentRequest":{"type":"object","properties":{
                "params":{"anyOf":[{"anyOf":[{"title":"Permission","x-description":"annotation","allOf":[{"$ref":"#/$defs/Permission"}]}]},{"type":"null"}]}
              }},
              "Permission":{"type":"object","properties":{"message":{"type":"string"}},"required":["message"]}
            }}
            """;
        var assembly = Compile(schema, new GenerationOptions
        {
            Namespace = "AnyOf", UseUnion = false, IncludedTypes = ["AgentRequest"],
        });
        const string json = "{\"params\":{\"message\":\"hello\"}}";
        Assert.Equal(json, Write(assembly, "AgentRequest", Read(assembly, "AgentRequest", json)));
    }

    [Fact]
    public void AnyOf_WithAllOfWrappedPrimitiveAlias_RoundTrips()
    {
        const string schema = """
            {"$defs":{
              "Number":{"type":"integer"},
              "Choice":{"anyOf":[{"allOf":[{"$ref":"#/$defs/Number"}]},{"type":"string"}]}
            }}
            """;
        var assembly = Compile(schema);
        Assert.Equal("42", Write(assembly, "Choice", Read(assembly, "Choice", "42")));
    }

    [Fact]
    public void AnyOf_WithInlineAllOfObject_RoundTripsBaseAndOwnProperties()
    {
        const string schema = """
            {"$defs":{
              "Choice":{"anyOf":[
                {"type":"object","properties":{"type":{"type":"string","const":"http"}},"required":["type"],"allOf":[{"$ref":"#/$defs/Http"}]},
                {"type":"null"}
              ]},
              "Http":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}
            }}
            """;
        var assembly = Compile(schema, new GenerationOptions
        {
            Namespace = "AnyOf", UseUnion = false, IncludedTypes = ["Choice"],
        });
        const string json = "{\"name\":\"agent\",\"type\":\"http\"}";
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void IncompatibleIntersection_SkipsOnlyThatAlternative()
    {
        const string schema = """
            {"$defs":{
              "Number":{"type":"integer"},
              "Choice":{"anyOf":[{"allOf":[{"$ref":"#/$defs/Number"}],"type":"string"},{"type":"boolean"}]}
            }}
            """;
        var assembly = Compile(schema);
        Assert.Equal("true", Write(assembly, "Choice", Read(assembly, "Choice", "true")));
        Assert.Throws<TargetInvocationException>(() => Read(assembly, "Choice", "42"));
    }

    [Fact]
    public void AllOfReferenceWrapper_WithUnknownSchemaConstraints_RemainsUnsupported()
    {
        const string schema = """
            {"$defs":{
              "Number":{"type":"integer"},
              "Choice":{"anyOf":[{"allOf":[{"$ref":"#/$defs/Number"}],"if":{"type":"string"}},{"type":"boolean"}]}
            }}
            """;
        Assert.Throws<SchemaLoadException>(() => new GeneratorPipeline().Generate(schema, new GenerationOptions()));
    }

    [Fact]
    public void InlineAllOfReference_ExcludesNull()
    {
        const string schema = """
            {"$defs":{
              "Base":{"type":"object","properties":{"name":{"type":"string"}}},
              "Choice":{"anyOf":[{"type":"object","properties":{"type":{"type":"string"}},"allOf":[{"$ref":"#/$defs/Base","not":{"type":"null"}}]},{"type":"null"}]}
            }}
            """;
        var assembly = Compile(schema);
        const string json = """{"name":"agent","type":"http"}""";
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void AllOf_RemovesNullFromNullableReference()
    {
        var assembly = Compile("""
            {"$defs":{
              "Maybe":{"anyOf":[{"type":"integer"},{"type":"null"}]},
              "Choice":{"allOf":[{"$ref":"#/$defs/Maybe"},{"not":{"type":"null"}}]}
            }}
            """);
        Assert.Equal("42", Write(assembly, "Choice", Read(assembly, "Choice", "42")));
        Assert.Throws<TargetInvocationException>(() => Read(assembly, "Choice", "null"));
        Assert.Throws<SchemaLoadException>(() => Compile("""{"allOf":[{"not":{"type":"string"}}]}"""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DiscriminatedOneOf_InsideAnyOf_RoundTrips(bool inline)
    {
        const string pet = """
            {"discriminator":{"propertyName":"kind","mapping":{"猫cat":"#/$defs/Cat","dog":"#/$defs/Dog"}},
             "oneOf":[{"$ref":"#/$defs/Cat"},{"$ref":"#/$defs/Dog"}]}
            """;
        var schema = """
            {"$defs":{
              PET_DEFINITION
              "Cat":{"properties":{"kind":{"type":"string"},"purrs":{"type":"boolean"}}},
              "Dog":{"properties":{"kind":{"type":"string"},"age":{"type":"integer"}}},
              "Choice":{"anyOf":[PET_BRANCH,{"type":"string"}]},
              "Envelope":{"properties":{"pets":{"type":"array","items":{"$ref":"#/$defs/Choice"}}}}
            }}
            """.Replace("PET_DEFINITION", inline ? "" : "\"Pet\":" + pet + ",")
               .Replace("PET_BRANCH", inline ? pet : """{"allOf":[{"$ref":"#/$defs/Pet"}]}""");
        var assembly = Compile(schema, new GenerationOptions { Namespace = "AnyOf", IncludedTypes = ["Envelope"] });
        const string json = """{"pets":[{"kind":"dog","age":2},"unknown",{"kind":"猫cat","purrs":true}]}""";
        Assert.Equal(json, Write(assembly, "Envelope", Read(assembly, "Envelope", json)));
        var escaped = Read(assembly, "Choice", """{"age":2,"kind":"d\u006fg"}""");
        Assert.Equal("""{"kind":"dog","age":2}""", Write(assembly, "Choice", escaped));
        var unicode = Read(assembly, "Choice", """{"kind":"猫\u0063at","purrs":true}""");
        Assert.Equal("""{"kind":"猫cat","purrs":true}""", Write(assembly, "Choice", unicode));
        Assert.Throws<TargetInvocationException>(() => Read(assembly, "Choice", """{"kind":"bird"}"""));
        Assert.Throws<TargetInvocationException>(() => Read(assembly, "Choice", """{"nested":{"kind":"猫cat"}}"""));
    }

    [Theory]
    [InlineData("type", "type", """{"type":"a"}""")]
    [InlineData("foo-bar", "foo_bar", """{"foo-bar":"a","foo_bar":"b"}""")]
    [InlineData("base", "baseValue", """{"base":"a","baseValue":"b"}""")]
    public void OverlappingProperties_RoundTrip(string parent, string child, string json)
    {
        var schema = """{"$defs":{"Choice":{"anyOf":[{"properties":{"CHILD":{"type":"string"}},"allOf":[{"$ref":"#/$defs/Base"}]},{"type":"null"}]},"Base":{"type":"object","properties":{"PARENT":{"type":"string"}}}}}"""
            .Replace("PARENT", parent).Replace("CHILD", child);
        var assembly = Compile(schema);
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void IncludeFilter_KeepsBranchDependencies()
    {
        var result = new GeneratorPipeline().Generate(
            Schema,
            new GenerationOptions { IncludedTypes = ["Pet"] }
        );
        Assert.Contains(result.Files, f => f.FileName == "Cat.g.cs");
        Assert.Contains(result.Files, f => f.FileName == "Dog.g.cs");
        Assert.DoesNotContain(result.Files, f => f.FileName == "Choice.g.cs");
    }

    [Theory]
    [InlineData("""{}""", """{"a":[1,true,null,{"x":"v"}]}""")]
    [InlineData("""true""", """[false,{"a":2}]""")]
    [InlineData("""{"type":"array","items":{"type":"array","items":{"type":"integer"}}}""", "[[1,2],[]]")]
    [InlineData("""{"type":"array","items":{"type":["integer","null"]}}""", "[1,null,3]")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"object","additionalProperties":{"type":"array","items":{"type":"boolean"}}}}""", """{"a":{"b":[true]}}""")]
    public void NestedPayloads_RoundTrip(string branch, string json)
    {
        var assembly = Compile("""{"$defs":{"Choice":{"anyOf":[BRANCH,{"type":"string"}]}}}""".Replace("BRANCH", branch));
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void SiblingConstraints_FilterAlternatives()
    {
        var assembly = Compile("""{"type":"string","anyOf":[{"type":"string"},{"type":"integer"}]}""");
        Assert.Equal("\"text\"", Write(assembly, "Root", Read(assembly, "Root", "\"text\"")));
        Assert.Throws<TargetInvocationException>(() => Read(assembly, "Root", "1"));
    }

    [Fact]
    public void MultipleReferencesAndNestedChoices_MergeRequiredProperties()
    {
        const string schema = """
        {"$defs":{
          "Choice":{"allOf":[{"$ref":"#/$defs/A"},{"allOf":[{"$ref":"#/$defs/B"}]}],
            "anyOf":[{"properties":{"left":{"type":"string"}}},{"properties":{"right":{"type":"integer"}}}]},
          "A":{"type":"object","properties":{"id":{"type":"number"}},"required":["id"]},
          "B":{"properties":{"id":{"type":"integer"},"name":{"type":"string"}},"required":["name"]}
        }}
        """;
        var assembly = Compile(schema);
        const string json = """{"id":42,"name":"test","right":3}""";
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void IntersectionOfUnions_KeepsOnlyCommonTypes()
    {
        var assembly = Compile("""
            {"$defs":{"Choice":{"allOf":[
              {"anyOf":[{"type":"number"},{"type":"string"}]},
              {"anyOf":[{"type":"integer"},{"type":"boolean"}]}
            ]}}}
            """);
        Assert.Equal("42", Write(assembly, "Choice", Read(assembly, "Choice", "42")));
        Assert.Throws<TargetInvocationException>(() => Read(assembly, "Choice", "1.5"));
    }

    [Theory]
    [InlineData("""{"$defs":{"Choice":{"allOf":[{"$ref":"#/$defs/Choice"}]}}}""")]
    [InlineData("""{"$defs":{"Choice":{"allOf":[{"type":"integer"},{"type":"boolean"}]}}}""")]
    [InlineData("""{"$defs":{"Choice":{"anyOf":[false,false]}}}""")]
    public void ImpossibleOrCyclicComposition_FailsGeneration(string schema)
    {
        Assert.Throws<SchemaLoadException>(() => Compile(schema));
    }

    [Fact]
    public void FlattenStrategy_MergesParentDeclaredLater()
    {
        var assembly = Compile("""
            {"$defs":{
              "Choice":{"allOf":[{"$ref":"#/$defs/Base"},{"properties":{"y":{"type":"string"}}}]},
              "Base":{"type":"object","properties":{"x":{"type":"integer"}}}
            }}
            """, new GenerationOptions { Namespace = "AnyOf", AllOfStrategy = AllOfStrategy.Flatten });
        Assert.Equal(typeof(object), assembly.GetType("AnyOf.Choice")!.BaseType);
        const string json = """{"x":1,"y":"two"}""";
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("[1,null]")]
    public void NamedAliasesAndBooleanSchemas_RoundTrip(string json)
    {
        var assembly = Compile("""
            {"$defs":{
              "Choice":{"anyOf":[{"$ref":"#/$defs/Never"},{"const":null},{"$ref":"#/$defs/Alias"},{"enum":[true,false]}]},
              "Never":false,"Alias":{"$ref":"#/$defs/Numbers"},
              "Numbers":{"allOf":[{"type":"array"},{"items":{"type":["integer","null"]}}]}
            }}
            """);
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void IntersectionOfRecursiveObjects_ReusesTheMergedChildType()
    {
        var assembly = Compile("""
            {"$defs":{
              "Choice":{"allOf":[{"$ref":"#/$defs/A"},{"$ref":"#/$defs/B"}]},
              "A":{"properties":{"a":{"type":"string"},"child":{"$ref":"#/$defs/A"}}},
              "B":{"properties":{"b":{"type":"integer"},"child":{"$ref":"#/$defs/B"}}}
            }}
            """);
        const string json = """{"child":{"child":{"a":"ok","b":2}}}""";
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Fact]
    public void NamedDictionaryInsideAllOf_PreservesEntries()
    {
        var assembly = Compile("""
            {"$defs":{
              "Choice":{"anyOf":[{"allOf":[{"$ref":"#/$defs/Bag"}]},{"type":"null"}]},
              "Bag":{"type":"object","additionalProperties":{"anyOf":[{"type":"integer"},{"type":"boolean"}]}}
            }}
            """);
        const string json = """{"x":1,"y":false}""";
        Assert.Equal(json, Write(assembly, "Choice", Read(assembly, "Choice", json)));
    }

    [Theory]
    [InlineData(TypeStyle.Class)]
    [InlineData(TypeStyle.Record)]
    [InlineData(TypeStyle.ReadonlyRecordStruct)]
    public void OptionalNullableProperties_PreservePresence(TypeStyle style)
    {
        const string schema = """
            {"$defs":{"Update":{"type":"object","properties":{
              "title":{"type":["string","null"]},
              "count":{"type":["integer","null"]},
              "choice":{"anyOf":[{"type":"boolean"},{"type":"null"}]},
              "requiredValue":{"type":["string","null"]}
            },"required":["requiredValue"]}}}
            """;
        var assembly = Compile(schema, new GenerationOptions
        {
            Namespace = "AnyOf", TypeStyle = style, UseRequiredModifier = true,
            ValueObjectTypes = style == TypeStyle.ReadonlyRecordStruct ? ["Update"] : [],
        });
        foreach (var json in new[]
        {
            """{"requiredValue":null}""",
            """{"title":null,"count":null,"choice":null,"requiredValue":null}""",
            """{"title":"new","count":0,"choice":false,"requiredValue":"yes"}""",
        })
        {
            var value = Read(assembly, "Update", json);
            Assert.Equal(json, Write(assembly, "Update", value));
            var title = value.GetType().GetProperty("Title")!.GetValue(value)!;
            Assert.Equal(json.Contains("title"), title.GetType().GetProperty("IsSpecified")!.GetValue(title));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TaggedRecordNames_AreIndependentOfOrder(bool reverse)
    {
        const string first = """{"properties":{"kind":{"const":"agent_message_chunk"},"text":{"type":"string"}},"required":["kind","text"]}""";
        const string second = """{"properties":{"kind":{"const":"state_update"}},"required":["kind"],"allOf":[{"$ref":"#/$defs/State"}]}""";
        const string template = """
            {"$defs":{
              "State":{"anyOf":[{"properties":{"state":{"const":"idle"}},"required":["state"]},{"properties":{"state":{"const":"running"}},"required":["state"]}]},
              "SessionUpdate":{"anyOf":[CASES]},
              "Envelope":{"properties":{"updates":{"type":"array","items":{"$ref":"#/$defs/SessionUpdate"}}},"required":["updates"]}
            }}
            """;
        var assembly = Compile(template.Replace("CASES", reverse ? second + "," + first : first + "," + second),
            new GenerationOptions { Namespace = "AnyOf", TypeStyle = TypeStyle.Record, UseRequiredModifier = true });
        Assert.NotNull(assembly.GetType("AnyOf.AgentMessageChunkSessionUpdate"));
        Assert.NotNull(assembly.GetType("AnyOf.StateUpdateSessionUpdate"));
        Assert.NotNull(assembly.GetType("AnyOf.IdleStateUpdateSessionUpdate"));
        const string json = """{"updates":[{"kind":"agent_message_chunk","text":"hi"},{"state":"idle","kind":"state_update"}]}""";
        Assert.Equal(json, Write(assembly, "Envelope", Read(assembly, "Envelope", json)));
    }
}
