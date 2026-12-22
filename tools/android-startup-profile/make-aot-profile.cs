#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

// Makes the start-up AOT profile of the Android head from the runtime's own log.
//
//   dotnet run tools/android-startup-profile/make-aot-profile.cs -- <logcat.txt> <folder of linked assemblies> <output.aotprofile>
//
// See README.md in this folder for the build that writes the log.
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;

if (args is not [var logPath, var assemblies, var output])
{
    Console.Error.WriteLine("usage: make-aot-profile.cs <logcat.txt> <assemblies folder> <output.aotprofile>");
    return 1;
}

// Several assemblies can hold an internal type of one name, such as SR, and the log does not name the
// assembly. The profile then names the method in each one: a method that is not used costs little.
var types = new Dictionary<string, List<TypeEntry>>();
foreach (var path in Directory.GetFiles(assemblies, "*.dll").Order(StringComparer.Ordinal))
{
    var pe = new PEReader(File.OpenRead(path));
    if (!pe.HasMetadata) { continue; }
    var reader = pe.GetMetadataReader();
    var image = new Image(reader.GetString(reader.GetAssemblyDefinition().Name),
        reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString().ToUpperInvariant());
    foreach (var handle in reader.TypeDefinitions)
    {
        var name = Names.Of(reader, handle);
        if (!types.TryGetValue(name, out var entries)) { types[name] = entries = []; }
        entries.Add(new TypeEntry(image, reader, handle));
    }
}

var writer = new ProfileWriter(types);
var seen = new HashSet<string>();
var skipped = new Dictionary<string, List<string>>();
foreach (var line in File.ReadLines(logPath))
{
    var match = Regex.Match(line, @"AOT:? NOT FOUND: (.*)\.\s*$");
    if (!match.Success || !seen.Add(match.Groups[1].Value)) { continue; }
    if (writer.TryAdd(match.Groups[1].Value) is { } reason)
    {
        if (!skipped.TryGetValue(reason, out var list)) { skipped[reason] = list = []; }
        list.Add(match.Groups[1].Value);
    }
}

Console.WriteLine($"{seen.Count} methods in the log, {writer.MethodCount} in the profile");
foreach (var (reason, list) in skipped.OrderByDescending(s => s.Value.Count))
{
    Console.WriteLine($"  skipped, {reason}: {list.Count}, such as {string.Join(" | ", list.Take(3))}");
}
if (writer.MethodCount == 0)
{
    // The README writes over the profile that the app is built with. Keep that one.
    Console.Error.WriteLine($"No profile written, {output} is not changed. Check that the phone ran the build with " +
        "-p:RecordStartupProfile=true, that the log holds the start of the app, and that the assemblies are from the same build.");
    return 1;
}
File.WriteAllBytes(output, writer.ToBytes());
return 0;

/// <summary>An assembly: the profile names it by its name and its module version id.</summary>
internal sealed record Image(string Name, string Mvid);

internal sealed record TypeEntry(Image Image, MetadataReader Reader, TypeDefinitionHandle Handle);

/// <summary>A type name of the log, such as <c>Ns.Outer`1/Inner&lt;int, string&gt;[]</c>.</summary>
internal sealed record TypeName(string Name, ImmutableArray<TypeName> Arguments, string Suffix)
{
    public static TypeName Parse(string text)
    {
        var position = 0;
        var type = Parse(text, ref position);
        return position == text.Length ? type : throw new FormatException(text);
    }

    public static ImmutableArray<TypeName> ParseList(string text)
    {
        var position = 0;
        var list = ParseList(text, ref position);
        return position == text.Length ? list : throw new FormatException(text);
    }

    private static ImmutableArray<TypeName> ParseList(string text, ref int position)
    {
        var list = ImmutableArray.CreateBuilder<TypeName>();
        do
        {
            while (position < text.Length && text[position] is ',' or ' ') { position++; }
            list.Add(Parse(text, ref position));
        }
        while (position < text.Length && text[position] == ',');
        return list.ToImmutable();
    }

    private static TypeName Parse(string text, ref int position)
    {
        var start = position;
        // A compiler-made name has angle brackets of its own: at its start, or after '/' or '.'.
        while (position < text.Length && text[position] is not (',' or '>' or '[' or '&' or '*'))
        {
            if (text[position] != '<') { position++; continue; }
            if (position > start && text[position - 1] is not ('/' or '.')) { break; }
            var depth = 0;
            do { depth += text[position] == '<' ? 1 : text[position] == '>' ? -1 : 0; position++; } while (depth > 0);
        }
        var name = text[start..position];
        ImmutableArray<TypeName> arguments = [];
        if (position < text.Length && text[position] == '<')
        {
            position++;
            arguments = ParseList(text, ref position);
            if (position >= text.Length || text[position] != '>') { throw new FormatException(text); }
            position++;
        }
        start = position;
        while (position < text.Length && (text[position] is '[' or ']' or '&' or '*' || (text[position] == ',' && text[position - 1] is '[' or ','))) { position++; }
        return new TypeName(Names.Shorts.GetValueOrDefault(name, name), arguments, text[start..position]);
    }

    public override string ToString() =>
        Name + (Arguments.IsEmpty ? "" : $"<{string.Join(", ", Arguments)}>") + Suffix;
}

/// <summary>Names of types as the Mono runtime writes them.</summary>
internal sealed class Names : ISignatureTypeProvider<string, (ImmutableArray<TypeName> Type, ImmutableArray<TypeName> Method)>
{
    public static readonly Dictionary<string, string> Aliases = new()
    {
        ["void"] = "System.Void", ["bool"] = "System.Boolean", ["char"] = "System.Char", ["sbyte"] = "System.SByte",
        ["byte"] = "System.Byte", ["int16"] = "System.Int16", ["uint16"] = "System.UInt16", ["int"] = "System.Int32",
        ["uint"] = "System.UInt32", ["long"] = "System.Int64", ["ulong"] = "System.UInt64", ["single"] = "System.Single",
        ["double"] = "System.Double", ["string"] = "System.String", ["object"] = "System.Object",
        ["intptr"] = "System.IntPtr", ["uintptr"] = "System.UIntPtr", ["typedbyref"] = "System.TypedReference",
    };

    public static readonly Dictionary<string, string> Shorts = Aliases.ToDictionary(a => a.Value, a => a.Key);

    public static string Of(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = reader.GetString(type.Name);
        if (type.GetDeclaringType() is { IsNil: false } outer) { return Of(reader, outer) + "/" + name; }
        var ns = reader.GetString(type.Namespace);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => Shorts["System." + typeCode];

    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Of(reader, handle);

    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
    {
        var type = reader.GetTypeReference(handle);
        var name = reader.GetString(type.Name);
        if (type.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            return GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, 0) + "/" + name;
        }
        var ns = reader.GetString(type.Namespace);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    public string GetTypeFromSpecification(MetadataReader reader, (ImmutableArray<TypeName>, ImmutableArray<TypeName>) context, TypeSpecificationHandle handle, byte rawTypeKind) =>
        reader.GetTypeSpecification(handle).DecodeSignature(this, context);

    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(", ", typeArguments)}>";
    public string GetGenericTypeParameter((ImmutableArray<TypeName> Type, ImmutableArray<TypeName> Method) context, int index) => index < context.Type.Length ? context.Type[index].ToString() : "!" + index;
    public string GetGenericMethodParameter((ImmutableArray<TypeName> Type, ImmutableArray<TypeName> Method) context, int index) => index < context.Method.Length ? context.Method[index].ToString() : "!!" + index;
    public string GetSZArrayType(string elementType) => elementType + "[]";
    public string GetArrayType(string elementType, ArrayShape shape) => $"{elementType}[{new string(',', shape.Rank - 1)}]";
    public string GetByReferenceType(string elementType) => elementType + "&";
    public string GetPointerType(string elementType) => elementType + "*";
    public string GetFunctionPointerType(MethodSignature<string> signature) => "*()";
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
    public string GetPinnedType(string elementType) => elementType;
}

/// <summary>
/// Writes the format that Mono's AOT compiler reads (<c>aot.h</c>, version 1.0): records of
/// images, types, generic arguments and methods, each with an id that later records use.
/// </summary>
internal sealed class ProfileWriter(Dictionary<string, List<TypeEntry>> types)
{
    private const byte ImageRecord = 1, TypeRecord = 2, InstanceRecord = 3, MethodRecord = 4, ClassType = 0x12;
    private static readonly Names Provider = new();
    private readonly MemoryStream _records = new();
    private readonly Dictionary<object, int> _ids = [];
    private int _nextId;

    public int MethodCount { get; private set; }

    /// <summary>Adds the method of one log line. Returns why not, or null.</summary>
    public string? TryAdd(string text)
    {
        if (text.StartsWith('(')) { return "wrapper"; }
        // "Class:Method (parameters)", and "Class:Method<arguments> (parameters)".
        var parameterStart = text.LastIndexOf(" (", StringComparison.Ordinal);
        var colon = parameterStart < 0 ? -1 : text.IndexOf(':');
        if (colon < 0) { return "not a method"; }
        var parameters = text[(parameterStart + 2)..^1];
        var name = text[(colon + 1)..parameterStart];

        TypeName owner;
        ImmutableArray<TypeName> methodArguments = [];
        try
        {
            owner = TypeName.Parse(text[..colon]);
            if (name.EndsWith('>') && !name.StartsWith('<') && name.IndexOf('<') is > 0 and var open)
            {
                methodArguments = TypeName.ParseList(name[(open + 1)..^1]);
                name = name[..open];
            }
        }
        catch (FormatException) { return "name not read"; }

        if (!types.TryGetValue(FullName(owner), out var entries)) { return "type not found"; }
        var reason = "method not found";
        foreach (var entry in entries)
        {
            if (Find(entry, owner, name, methodArguments, parameters) is not { } signature) { continue; }
            var instance = methodArguments.IsEmpty ? -1 : Instance(methodArguments);
            if (Type(owner, entry) is not { } ownerId || instance is null) { return "generic argument not a plain type"; }

            Write(MethodRecord);
            Int(ownerId); Int(instance.Value); Int(signature.ParameterCount); String(name); String(signature.Text);
            MethodCount++;
            reason = null;
        }
        return reason;
    }

    public byte[] ToBytes()
    {
        using var file = new MemoryStream();
        file.Write("AOTPROFILE"u8);
        file.Write(BitConverter.GetBytes(0x00010000));
        _records.WriteTo(file);
        file.Write([0, 0, 0, 0, 0]);
        return file.ToArray();
    }

    private static (int ParameterCount, string Text)? Find(
        TypeEntry type, TypeName owner, string name, ImmutableArray<TypeName> methodArguments, string parameters)
    {
        foreach (var handle in type.Reader.GetTypeDefinition(type.Handle).GetMethods())
        {
            var method = type.Reader.GetMethodDefinition(handle);
            if (type.Reader.GetString(method.Name) != name) { continue; }
            var signature = method.DecodeSignature(Provider, (owner.Arguments, methodArguments));
            if (signature.GenericParameterCount != methodArguments.Length) { continue; }
            var list = string.Join(",", signature.ParameterTypes);
            if (list == parameters) { return (signature.ParameterTypes.Length, $"{signature.ReturnType}({list})"); }
        }
        return null;
    }

    private static string FullName(TypeName type) => Names.Aliases.GetValueOrDefault(type.Name, type.Name);

    private int? Type(TypeName type, TypeEntry? entry = null)
    {
        if (type.Suffix.Length > 0) { return null; }
        entry ??= types.GetValueOrDefault(FullName(type))?[0];
        if (entry is null) { return null; }
        if (_ids.TryGetValue((entry.Image, type.ToString()), out var known)) { return known; }

        var instance = type.Arguments.IsEmpty ? -1 : Instance(type.Arguments);
        if (instance is null) { return null; }
        if (!_ids.TryGetValue(entry.Image, out var image))
        {
            image = _ids[entry.Image] = Write(ImageRecord);
            String(entry.Image.Name); String(entry.Image.Mvid);
        }
        var id = _ids[(entry.Image, type.ToString())] = Write(TypeRecord);
        _records.WriteByte(ClassType);
        Int(image); Int(instance.Value);
        // The name of a type with no namespace starts with a dot, as the runtime's own recorder writes it.
        var full = FullName(type);
        String(full.Split('/')[0].Contains('.') ? full : "." + full);
        return id;
    }

    private int? Instance(ImmutableArray<TypeName> arguments)
    {
        var ids = new List<int>();
        foreach (var argument in arguments)
        {
            if (Type(argument) is not { } id) { return null; }
            ids.Add(id);
        }
        var key = string.Join(",", ids);
        if (_ids.TryGetValue(key, out var known)) { return known; }
        var instance = _ids[key] = Write(InstanceRecord);
        Int(ids.Count);
        ids.ForEach(Int);
        return instance;
    }

    /// <summary>Starts a record, and returns its new id.</summary>
    private int Write(byte record)
    {
        _records.WriteByte(record);
        Int(_nextId);
        return _nextId++;
    }

    private void Int(int value) => _records.Write(BitConverter.GetBytes(value));

    private void String(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Int(bytes.Length);
        _records.Write(bytes);
    }
}
