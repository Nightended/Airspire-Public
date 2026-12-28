using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Airspire.ModInterop;

/// <summary>
/// Redirects methods of one loaded assembly with the runtime's hot reload API, which is how mods patch the game: iOS allows
/// no writable executable memory, and the interpreter has no compiled code to write a jump into. Each update gives a method a
/// new body that passes its arguments on to another method, so the assembly must have been loaded as updatable.
/// </summary>
internal sealed class MethodDetour : IDisposable
{
    private readonly Assembly _assembly;
    private readonly PEReader _pe;
    private readonly MetadataReader _baseline;
    private readonly Guid _moduleId;
    private int _generation;
    internal MetadataReader Baseline => _baseline;
    internal int Generation => _generation;
    internal long UpdateBytes { get; private set; }
    private Guid _previousUpdate;
    private int _strings, _userStrings, _blobs, _guids, _signatureRows;

    /// <param name="image">The bytes used to load the assembly. Updates use their metadata.</param>
    internal MethodDetour(Assembly assembly, byte[] image)
    {
        _assembly = assembly;
        // No IL is read from the original PE. Keep the metadata snapshot only.
        _pe = new PEReader(new MemoryStream(image, writable: false), PEStreamOptions.PrefetchMetadata);
        _baseline = _pe.GetMetadataReader();
        _moduleId = _baseline.GetGuid(_baseline.GetModuleDefinition().Mvid);
        if (assembly.ManifestModule.ModuleVersionId != _moduleId)
        {
            _pe.Dispose();
            throw new InvalidDataException("Method-update image and assembly differ.");
        }
        _strings = _baseline.GetHeapSize(HeapIndex.String);
        _userStrings = _baseline.GetHeapSize(HeapIndex.UserString);
        _blobs = _baseline.GetHeapSize(HeapIndex.Blob);
        _guids = _baseline.GetHeapSize(HeapIndex.Guid);
        _signatureRows = _baseline.GetTableRowCount(TableIndex.StandAloneSig);
    }

    /// <summary>
    /// The pointer <see cref="Redirect"/> takes for a method. The interpreter's <c>calli</c> expects what its own <c>ldftn</c> makes;
    /// in this app <see cref="RuntimeMethodHandle.GetFunctionPointer"/> gives a native entry point instead, and a call through it crashes.
    /// </summary>
    public static IntPtr FunctionPointer(MethodInfo target)
    {
        var load = new DynamicMethod("FunctionPointer", typeof(IntPtr), Type.EmptyTypes, typeof(MethodDetour).Module, skipVisibility: true);
        var il = load.GetILGenerator();
        il.Emit(OpCodes.Ldftn, target);
        il.Emit(OpCodes.Ret);
        return ((Func<IntPtr>)load.CreateDelegate(typeof(Func<IntPtr>)))();
    }

    // A metadata update replaces the definition, not a single instantiation.
    // Dispatch by exact runtime type and leave the original IL as the fallback.
    private sealed record Dispatch(byte[] Original, int Stack, int TypeVariable, int TypeLookup,
        Dictionary<Type, IntPtr> Routes);
    private readonly Dictionary<int, Dispatch> _dispatch = new();

    private Dispatch GenericPlan(MethodInfo method)
    {
        var args = method.GetGenericArguments();
        if (args.Length != 1 || args[0].Module != method.Module || !args[0].IsValueType ||
            args[0].IsGenericType || args[0].IsByRefLike || args[0].IsPrimitive)
            throw new NotSupportedException(Name(method) + " requires one local, concrete struct argument.");
        if (_dispatch.TryGetValue(method.MetadataToken, out var cached)) return cached;
        var open = method.GetGenericMethodDefinition();
        var body = open.GetMethodBody();
        if (body == null || body.ExceptionHandlingClauses.Count != 0 || body.LocalVariables.Count != 0 ||
            open.ReturnType.ContainsGenericParameters || open.GetParameters().Any(p =>
                p.ParameterType.ContainsGenericParameters && !p.ParameterType.IsGenericParameter))
            throw new NotSupportedException(Name(method) + " requires a simple generic body and by-value T.");
        var (variable, getType) = GenericTokens(method);
        var plan = new Dispatch(body.GetILAsByteArray()!, body.MaxStackSize, variable, getType, new());
        _dispatch.Add(method.MetadataToken, plan);
        return plan;
    }

    // The !!0 signature and Type.GetTypeFromHandle belong to the baseline,
    // independent of the concrete struct used by a particular dispatch.
    private (Module Module, int Variable, int Lookup)? _genericTokens;
    private (int, int) GenericTokens(MethodInfo method)
    {
        if (_genericTokens is { } cached && cached.Module == method.Module)
            return (cached.Variable, cached.Lookup);
        int variable = 0, getType = 0;
        for (int i = 1; i <= _baseline.GetTableRowCount(TableIndex.TypeSpec); i++)
        {
            var h = MetadataTokens.TypeSpecificationHandle(i);
            var blob = _baseline.GetBlobReader(_baseline.GetTypeSpecification(h).Signature);
            if (blob.Length == 2 && blob.ReadByte() == 0x1e && blob.ReadByte() == 0)
            { variable = MetadataTokens.GetToken(h); break; }
        }
        foreach (var h in _baseline.MemberReferences)
        {
            var member = _baseline.GetMemberReference(h);
            if (!_baseline.StringComparer.Equals(member.Name, "GetTypeFromHandle")) continue;
            if (method.Module.ResolveMethod(MetadataTokens.GetToken(h))?.DeclaringType == typeof(Type))
            { getType = MetadataTokens.GetToken(h); break; }
        }
        if (variable == 0 || getType == 0) throw new NotSupportedException(Name(method) + " lacks runtime type tokens.");
        _genericTokens = (method.Module, variable, getType);
        return (variable, getType);
    }

    /// <summary>Throws, naming the method, when <see cref="Redirect"/> cannot take it, so a caller can refuse it before an update.</summary>
    public void Check(MethodBase source)
    {
        if (source.Module.Assembly != _assembly)
            throw new ArgumentException($"{Name(source)} is in {source.Module.Assembly.GetName().Name}: only methods of {_assembly.GetName().Name} can be redirected.");
        if (source.DeclaringType is { IsGenericType: true } || source.ContainsGenericParameters)
            throw new NotSupportedException($"{Name(source)} requires a closed method on a non-generic type.");
        if (source is MethodInfo { IsGenericMethod: true } method) GenericPlan(method);
    }

    /// <summary>
    /// Applies one update for all of them. With none, the update changes no method but is still published: it adds one
    /// call-site signature that nothing uses, since Mono cancels an update with nothing in its edit log.
    /// </summary>
    /// <param name="redirects">Each target comes from <see cref="FunctionPointer"/> and takes the source's arguments, <c>this</c> first.</param>
    public void Redirect(IReadOnlyList<(MethodBase Source, IntPtr Target)> redirects)
        => Apply(redirects, null);

    // An ordinary IL body with no generated method, function pointer or calli.
    internal void ProbeConstant(MethodInfo method)
    {
        Check(method);
        if (_assembly.GetName().Name != "AirspireHarmonyFixture" ||
            method.DeclaringType?.FullName != "Airspire.HarmonyFixture.Arithmetic" ||
            method.Name != "MetadataProbe" || !method.IsStatic ||
            method.ReturnType != typeof(int) || method.GetParameters().Length != 0)
            throw new InvalidDataException("Expected the embedded metadata probe.");
        Apply(Array.Empty<(MethodBase, IntPtr)>(), method);
    }

    private void Apply(IReadOnlyList<(MethodBase Source, IntPtr Target)> redirects, MethodInfo? probe)
    {
        foreach (var (source, _) in redirects) Check(source);
        if (redirects.Select(r => r.Source.MetadataToken).Distinct().Count() != redirects.Count)
            throw new ArgumentException("A method can be redirected only once in an update.");
        var generation = _generation + 1;
        var signatureRows = _signatureRows;
        var metadata = new MetadataBuilder(_userStrings, _strings, _blobs, _guids);
        var update = Guid.NewGuid();
        metadata.AddModule(generation, metadata.GetOrAddString(_baseline.GetString(_baseline.GetModuleDefinition().Name)),
            metadata.GetOrAddGuid(_moduleId), metadata.GetOrAddGuid(update), metadata.GetOrAddGuid(_previousUpdate));

        var il = new BlobBuilder();
        il.WriteUInt32(0); // A body's address is its offset in this stream, and 0 means no body.
        var bodies = new MethodBodyStreamEncoder(il);
        var staged = new List<(int Token, Dispatch Plan)>();
        var methods = new List<MethodDefinitionHandle>();
        var signatures = new List<StandaloneSignatureHandle>();
        foreach (var (source, target) in redirects.OrderBy(r => r.Source.MetadataToken))
        {
            var handle = (MethodDefinitionHandle)MetadataTokens.EntityHandle(source.MetadataToken);
            var definition = _baseline.GetMethodDefinition(handle);
            var signature = _baseline.GetBlobBytes(definition.Signature);

            var arguments = new SignatureReader(signature).ParameterCount + (source.IsStatic ? 0 : 1);
            var code = new BlobBuilder();
            int stack = arguments + 1;
            void EmitCall(BlobBuilder output, IntPtr pointer, Type? argument, int variable)
            {
                metadata.AddStandaloneSignature(metadata.GetOrAddBlob(CallSignature(signature, definition.GetDeclaringType(), argument)));
                var callSite = MetadataTokens.StandaloneSignatureHandle(++signatureRows);
                signatures.Add(callSite);
                var parameters = argument == null ? null : ((MethodInfo)source).GetGenericMethodDefinition().GetParameters();
                for (int i = 0; i < arguments; i++)
                {
                    if (i < 4) output.WriteByte((byte)(0x02 + i));
                    else if (i < 256) { output.WriteByte(0x0E); output.WriteByte((byte)i); }
                    else { output.WriteByte(0xFE); output.WriteByte(0x09); output.WriteUInt16((ushort)i); }
                    int index = i - (source.IsStatic ? 0 : 1);
                    if (index >= 0 && parameters?[index].ParameterType.IsGenericParameter == true)
                    {
                        output.WriteByte(0x8c); output.WriteInt32(variable); // box !!0
                        output.WriteByte(0xa5); output.WriteInt32(argument!.MetadataToken); // unbox.any
                    }
                }
                output.WriteByte(0x21); output.WriteInt64(pointer);
                output.WriteByte(0xE0);
                output.WriteByte(0x29); output.WriteInt32(MetadataTokens.GetToken(callSite));
                output.WriteByte(0x2A);
            }
            if (source is MethodInfo { IsGenericMethod: true } closed)
            {
                var plan = GenericPlan(closed);
                var routes = new Dictionary<Type, IntPtr>(plan.Routes) { [closed.GetGenericArguments()[0]] = target };
                stack = Math.Max(stack, Math.Max(2, plan.Stack));
                foreach (var (argument, pointer) in routes)
                {
                    var branch = new BlobBuilder();
                    EmitCall(branch, pointer, argument, plan.TypeVariable);
                    code.WriteByte(0xd0); code.WriteInt32(plan.TypeVariable);
                    code.WriteByte(0x28); code.WriteInt32(plan.TypeLookup);
                    code.WriteByte(0xd0); code.WriteInt32(argument.MetadataToken);
                    code.WriteByte(0x28); code.WriteInt32(plan.TypeLookup);
                    code.WriteByte(0x40); code.WriteInt32(branch.Count); // bne.un
                    code.WriteBytes(branch.ToArray());
                }
                code.WriteBytes(plan.Original);
                staged.Add((closed.MetadataToken, plan with { Routes = routes }));
            }
            else EmitCall(code, target, null, 0);
            var body = bodies.AddMethodBody(code.Count, maxStack: stack, exceptionRegionCount: 0,
                hasSmallExceptionRegions: true, localVariablesSignature: default, attributes: MethodBodyAttributes.None);
            new BlobWriter(body.Instructions).WriteBytes(code.ToArray());

            metadata.AddMethodDefinition(definition.Attributes, definition.ImplAttributes,
                metadata.GetOrAddString(_baseline.GetString(definition.Name)), metadata.GetOrAddBlob(signature),
                body.Offset, FirstParameter(handle));
            methods.Add(handle);
        }
        if (probe != null)
        {
            var handle = (MethodDefinitionHandle)MetadataTokens.EntityHandle(probe.MetadataToken);
            var definition = _baseline.GetMethodDefinition(handle);
            var body = bodies.AddMethodBody(2, maxStack: 1, exceptionRegionCount: 0,
                hasSmallExceptionRegions: true, localVariablesSignature: default, attributes: MethodBodyAttributes.None);
            new BlobWriter(body.Instructions).WriteBytes(new byte[] { 0x1b, 0x2a }); // ldc.i4.5; ret
            metadata.AddMethodDefinition(definition.Attributes, definition.ImplAttributes,
                metadata.GetOrAddString(_baseline.GetString(definition.Name)),
                metadata.GetOrAddBlob(_baseline.GetBlobBytes(definition.Signature)), body.Offset, FirstParameter(handle));
            methods.Add(handle);
        }
        else if (redirects.Count == 0)
        {
            metadata.AddStandaloneSignature(metadata.GetOrAddBlob(new byte[] { 0x00, 0x00, 0x01 })); // static, no arguments, void
            signatures.Add(MetadataTokens.StandaloneSignatureHandle(++signatureRows));
        }
        foreach (var entity in methods.Select(m => (EntityHandle)m).Concat(signatures.Select(s => (EntityHandle)s)))
        {
            metadata.AddEncLogEntry(entity, EditAndContinueOperation.Default);
            metadata.AddEncMapEntry(entity);
        }

        var root = new MetadataRootBuilder(metadata, suppressValidation: true);
        var delta = new BlobBuilder();
        root.Serialize(delta, methodBodyStreamRva: 0, mappedFieldDataStreamRva: 0);
        // ApplyUpdate consumes the spans synchronously. Avoid flattening an
        // already contiguous delta (especially the growing GUID heap).
        static ReadOnlySpan<byte> Data(BlobBuilder builder)
        {
            foreach (var blob in builder.GetBlobs())
            {
                if (blob.Length == builder.Count) return blob.GetBytes().AsSpan();
                if (blob.Length != 0) break;
            }
            return builder.ToArray();
        }
        MetadataUpdater.ApplyUpdate(_assembly, Data(delta), Data(il), ReadOnlySpan<byte>.Empty);

        foreach (var entry in staged) _dispatch[entry.Token] = entry.Plan;
        _generation = generation;
        UpdateBytes += delta.Count + il.Count;
        _signatureRows = signatureRows;
        _previousUpdate = update;
        _strings += root.Sizes.HeapSizes[(int)HeapIndex.String]; // As Roslyn's deltas: this heap is joined unaligned, the others aligned.
        _userStrings += Aligned(root.Sizes, HeapIndex.UserString);
        _blobs += Aligned(root.Sizes, HeapIndex.Blob);
        _guids = root.Sizes.HeapSizes[(int)HeapIndex.Guid]; // This heap alone is written whole, padded up to its start.
    }

    public void Dispose() => _pe.Dispose();

    private static string Name(MethodBase method) => $"{method.DeclaringType?.FullName}.{method.Name}";

    private static int Aligned(MetadataSizes sizes, HeapIndex heap) => (sizes.HeapSizes[(int)heap] + 3) & ~3;

    /// <summary>A method row names the first of its parameter rows, or the first of the next method's when it has none.</summary>
    private ParameterHandle FirstParameter(MethodDefinitionHandle method)
    {
        for (var row = MetadataTokens.GetRowNumber(method); row <= _baseline.GetTableRowCount(TableIndex.MethodDef); row++)
        {
            var parameters = _baseline.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row)).GetParameters();
            if (parameters.Count > 0) return parameters.First();
        }
        return MetadataTokens.ParameterHandle(_baseline.GetTableRowCount(TableIndex.Param) + 1);
    }

    /// <summary>The source's own signature as a static call site: <c>this</c> becomes the first argument.</summary>
    private byte[] CallSignature(byte[] signature, TypeDefinitionHandle declaringType, Type? argument)
    {
        var reader = new SignatureReader(signature);
        var result = new BlobBuilder();
        result.WriteByte(0); // default managed call, no "this"
        result.WriteCompressedInteger(reader.ParameterCount + (reader.HasThis ? 1 : 0));
        var afterReturn = reader.SkipType(reader.Position);
        result.WriteBytes(signature, reader.Position, afterReturn - reader.Position);
        if (reader.HasThis)
        {
            var type = _baseline.GetTypeDefinition(declaringType);
            var valueType = IsValueType(type);
            if (valueType) result.WriteByte(0x10); // byref
            result.WriteByte((byte)(valueType ? 0x11 : 0x12));
            result.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(declaringType));
        }
        if (argument == null) result.WriteBytes(signature, afterReturn, signature.Length - afterReturn);
        else for (int at = afterReturn; at < signature.Length;)
        {
            int next = reader.SkipType(at);
            if (signature[at] == 0x1e && next == at + 2 && signature[at + 1] == 0)
            {
                result.WriteByte(0x11);
                result.WriteCompressedInteger(CodedIndex.TypeDefOrRefOrSpec(MetadataTokens.EntityHandle(argument.MetadataToken)));
            }
            else result.WriteBytes(signature, at, next - at);
            at = next;
        }
        return result.ToArray();
    }

    private bool IsValueType(TypeDefinition type)
    {
        if (type.BaseType.Kind != HandleKind.TypeReference) return false;
        var parent = _baseline.GetTypeReference((TypeReferenceHandle)type.BaseType);
        var name = _baseline.GetString(parent.Name);
        return _baseline.GetString(parent.Namespace) == "System" && name is "ValueType" or "Enum";
    }

    private sealed class SignatureReader
    {
        private readonly byte[] _data;
        public readonly bool HasThis, IsGeneric;
        public readonly int ParameterCount, Position;

        public SignatureReader(byte[] signature)
        {
            _data = signature;
            HasThis = (_data[0] & 0x20) != 0;
            IsGeneric = (_data[0] & 0x10) != 0;
            var at = 1;
            if (IsGeneric) Compressed(ref at);
            ParameterCount = Compressed(ref at);
            Position = at;
        }

        private int Compressed(ref int at)
        {
            var first = _data[at++];
            if ((first & 0x80) == 0) return first;
            if ((first & 0x40) == 0) return ((first & 0x3F) << 8) | _data[at++];
            var value = ((first & 0x1F) << 24) | (_data[at] << 16) | (_data[at + 1] << 8) | _data[at + 2];
            at += 3;
            return value;
        }

        public int SkipType(int at)
        {
            var kind = _data[at++];
            switch (kind)
            {
                case 0x1F or 0x20: Compressed(ref at); return SkipType(at); // custom modifier
                case 0x0F or 0x10 or 0x1D or 0x45: return SkipType(at); // pointer, byref, vector, pinned
                case 0x11 or 0x12 or 0x13 or 0x1E: Compressed(ref at); return at; // value type, class, type or method variable
                case 0x14: // array
                    at = SkipType(at);
                    Compressed(ref at);
                    for (var sizes = Compressed(ref at); sizes > 0; sizes--) Compressed(ref at);
                    for (var bounds = Compressed(ref at); bounds > 0; bounds--) Compressed(ref at);
                    return at;
                case 0x15: // generic instance
                    at++;
                    Compressed(ref at);
                    for (var count = Compressed(ref at); count > 0; count--) at = SkipType(at);
                    return at;
                case 0x1B: // function pointer
                    var generic = (_data[at++] & 0x10) != 0;
                    if (generic) Compressed(ref at);
                    var parameters = Compressed(ref at);
                    for (var i = 0; i <= parameters; i++)
                    {
                        if (_data[at] == 0x41) at++;
                        at = SkipType(at);
                    }
                    return at;
                default: return at; // primitives, object, string, typed reference, void
            }
        }
    }
}
