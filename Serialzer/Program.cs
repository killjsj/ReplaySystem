using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

internal static class Program
{
    private const string NetworkMessageFullName = "Mirror.NetworkMessage";

    // --no-ref 模式下的全局状态
    private static bool _noRef;
    private static ModuleDefinition _targetModule = null!;

    private static readonly Dictionary<string, string> ScalarReadMethods = new(StringComparer.Ordinal)
    {
        ["System.Boolean"] = "ReadBool",
        ["System.Byte"] = "ReadByte",
        ["System.SByte"] = "ReadSByte",
        ["System.Char"] = "ReadChar",
        ["System.Int16"] = "ReadShort",
        ["System.UInt16"] = "ReadUShort",
        ["System.Int32"] = "ReadInt",
        ["System.UInt32"] = "ReadUInt",
        ["System.Int64"] = "ReadLong",
        ["System.UInt64"] = "ReadULong",
        ["System.Single"] = "ReadFloat",
        ["System.Double"] = "ReadDouble",
        ["System.Decimal"] = "ReadDecimal",
        ["System.String"] = "ReadString",

        ["UnityEngine.Vector2"] = "ReadVector2",
        ["UnityEngine.Vector3"] = "ReadVector3",
        ["UnityEngine.Vector4"] = "ReadVector4",
        ["UnityEngine.Vector2Int"] = "ReadVector2Int",
        ["UnityEngine.Vector3Int"] = "ReadVector3Int",
        ["UnityEngine.Color"] = "ReadColor",
        ["UnityEngine.Color32"] = "ReadColor32",
        ["UnityEngine.Quaternion"] = "ReadQuaternion",
        ["UnityEngine.Rect"] = "ReadRect",
        ["UnityEngine.Plane"] = "ReadPlane",
        ["UnityEngine.Ray"] = "ReadRay",
        ["UnityEngine.Matrix4x4"] = "ReadMatrix4x4",

        ["System.Guid"] = "ReadGuid",
        ["System.DateTime"] = "ReadDateTime",
        ["System.Uri"] = "ReadUri",
        ["Mirror.NetworkIdentity"] = "ReadNetworkIdentity",
        ["Mirror.NetworkBehaviour"] = "ReadNetworkBehaviour",
        ["Mirror.NetworkBehaviourSyncVar"] = "ReadNetworkBehaviourSyncVar",
        ["UnityEngine.Transform"] = "ReadTransform",
        ["UnityEngine.GameObject"] = "ReadGameObject",
        ["UnityEngine.Texture2D"] = "ReadTexture2D",
        ["UnityEngine.Sprite"] = "ReadSprite",
    };

    private static readonly Dictionary<string, string> ScalarWriteMethods = new(StringComparer.Ordinal)
    {
        ["System.Boolean"] = "WriteBool",
        ["System.Byte"] = "WriteByte",
        ["System.SByte"] = "WriteSByte",
        ["System.Char"] = "WriteChar",
        ["System.Int16"] = "WriteShort",
        ["System.UInt16"] = "WriteUShort",
        ["System.Int32"] = "WriteInt",
        ["System.UInt32"] = "WriteUInt",
        ["System.Int64"] = "WriteLong",
        ["System.UInt64"] = "WriteULong",
        ["System.Single"] = "WriteFloat",
        ["System.Double"] = "WriteDouble",
        ["System.Decimal"] = "WriteDecimal",
        ["System.String"] = "WriteString",

        ["UnityEngine.Vector2"] = "WriteVector2",
        ["UnityEngine.Vector3"] = "WriteVector3",
        ["UnityEngine.Vector4"] = "WriteVector4",
        ["UnityEngine.Vector2Int"] = "WriteVector2Int",
        ["UnityEngine.Vector3Int"] = "WriteVector3Int",
        ["UnityEngine.Color"] = "WriteColor",
        ["UnityEngine.Color32"] = "WriteColor32",
        ["UnityEngine.Quaternion"] = "WriteQuaternion",
        ["UnityEngine.Rect"] = "WriteRect",
        ["UnityEngine.Plane"] = "WritePlane",
        ["UnityEngine.Ray"] = "WriteRay",
        ["UnityEngine.Matrix4x4"] = "WriteMatrix4x4",

        ["System.Guid"] = "WriteGuid",
        ["System.DateTime"] = "WriteDateTime",
        ["System.Uri"] = "WriteUri",
        ["Mirror.NetworkIdentity"] = "WriteNetworkIdentity",
        ["Mirror.NetworkBehaviour"] = "WriteNetworkBehaviour",
        ["Mirror.NetworkBehaviourSyncVar"] = "WriteNetworkBehaviourSyncVar",
        ["UnityEngine.Transform"] = "WriteTransform",
        ["UnityEngine.GameObject"] = "WriteGameObject",
        ["UnityEngine.Texture2D"] = "WriteTexture2D",
        ["UnityEngine.Sprite"] = "WriteSprite",
    };

    // ====================================================================
    // Main
    // ====================================================================

    public static int Main(string[] args)
    {
        bool noRef = false;
        List<string> positional = new();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];

            if (a == "--no-ref")
            {
                noRef = true;
                continue;
            }

            if (a == "--ref")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("--ref requires a DLL path.");
                    return 1;
                }
                positional.Add(a);
                positional.Add(args[++i]);
                continue;
            }

            positional.Add(a);
        }

        if (positional.Count < 2)
        {
            PrintUsage();
            return 1;
        }

        string assemblyPath = Path.GetFullPath(positional[0]);
        string outputDirectory = Path.GetFullPath(positional[1]);

        if (!File.Exists(assemblyPath))
        {
            Console.Error.WriteLine($"Assembly not found:\n{assemblyPath}");
            return 2;
        }

        List<string> referencePaths = ParseReferencePaths(positional.Skip(2).ToArray());

        _noRef = noRef;

        try
        {
            Generate(assemblyPath, outputDirectory, referencePaths);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Generation failed:");
            Console.Error.WriteLine(ex);
            return 10;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            Usage:

              Serialzer.exe <TargetAssembly.dll> <OutputDirectory> [references...] [--no-ref]

              --no-ref       Copy message types into generated code (no dependency on the target assembly).
              --ref <path>   register an additional reference dll
            """);
    }

    private static List<string> ParseReferencePaths(string[] args)
    {
        List<string> result = new();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (arg.Equals("--ref", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException("--ref requires a DLL path.");

                result.Add(Path.GetFullPath(args[++i]));
                continue;
            }

            result.Add(Path.GetFullPath(arg));
        }

        return result
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ====================================================================
    // 主流程
    // ====================================================================

    private static void Generate(
        string assemblyPath,
        string outputDirectory,
        List<string> referencePaths)
    {
        _ = Directory.CreateDirectory(outputDirectory);

        MultiAssemblyResolver resolver = new();

        string targetDirectory = Path.GetDirectoryName(assemblyPath)
            ?? Directory.GetCurrentDirectory();

        resolver.AddSearchDirectory(targetDirectory);

        foreach (string referencePath in referencePaths)
        {
            if (!File.Exists(referencePath))
            {
                Console.WriteLine($"WARNING: reference not found: {referencePath}");
                continue;
            }

            string? dir = Path.GetDirectoryName(referencePath);
            if (!string.IsNullOrEmpty(dir))
                resolver.AddSearchDirectory(dir);

            resolver.RegisterPath(referencePath);
        }

        foreach (string dll in Directory.GetFiles(
                     targetDirectory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            resolver.AddSearchDirectory(Path.GetDirectoryName(dll)!);
            resolver.RegisterPath(dll);
        }

        AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(
            assemblyPath,
            new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadSymbols = false
            });

        _targetModule = assembly.MainModule;

        Console.WriteLine($"Target: {assembly.Name.Name}");
        Console.WriteLine($"References: {assembly.MainModule.AssemblyReferences.Count}");
        Console.WriteLine($"Mode: {(_noRef ? "--no-ref (types will be copied)" : "default (reference target assembly)")}");
        List<MessageInfo> messages =
            FindNetworkMessagesRecursive(assembly, resolver);

        Console.WriteLine($"Found {messages.Count} NetworkMessage type(s).");
        Console.WriteLine();

        foreach (MessageInfo message in messages)
        {
            Console.WriteLine($"  {message.Type.FullName}");
            Console.WriteLine($"      Namespace : {message.Namespace}");
            Console.WriteLine($"      Fields    : {message.Fields.Count}");
        }

        Console.WriteLine();

        if (_noRef)
        {
            HashSet<TypeDefinition> deps = CollectDependencies(messages, assembly.MainModule);
            Console.WriteLine($"Copying {deps.Count} type definition(s)...");
            GenerateCopiedTypes(outputDirectory, deps, assembly.MainModule);
            Console.WriteLine();
        }

        GenerateMessageFiles(outputDirectory, messages);
        GenerateDispatcherFile(outputDirectory, messages);

        Console.WriteLine();
        Console.WriteLine($"Generated to:\n{outputDirectory}");
    }
    private static List<MessageInfo> FindNetworkMessagesRecursive(
    AssemblyDefinition root,
    MultiAssemblyResolver resolver)
    {
        List<MessageInfo> result = new();

        Queue<AssemblyDefinition> queue = new();
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> messageTypes = new(StringComparer.Ordinal);

        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            AssemblyDefinition current = queue.Dequeue();

            string assemblyKey =
                current.FullName ??
                current.Name?.Name ??
                current.MainModule.Mvid.ToString();

            if (!visited.Add(assemblyKey))
                continue;

            Console.WriteLine($"Scanning assembly: {current.Name.Name}");

            // 扫描当前程序集的所有 module
            foreach (ModuleDefinition module in current.Modules)
            {
                foreach (MessageInfo message in FindNetworkMessages(module))
                {
                    // 防止同一个类型因为引用链重复出现
                    if (messageTypes.Add(message.Type.FullName))
                        result.Add(message);
                }
            }

            // 继续扫描所有引用
            foreach (AssemblyNameReference reference
                     in current.MainModule.AssemblyReferences)
            {
                try
                {
                    AssemblyDefinition dependency = resolver.Resolve(reference);

                    if (dependency == current)
                        continue;

                    queue.Enqueue(dependency);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"WARNING: failed to resolve reference " +
                        $"{reference.FullName}: {ex.Message}");
                }
            }
        }

        return result
            .OrderBy(x => x.Namespace, StringComparer.Ordinal)
            .ThenBy(x => x.Type.FullName, StringComparer.Ordinal)
            .ToList();
    }
    // ====================================================================
    // 数据模型
    // ====================================================================

    private sealed class SerializableField
    {
        public FieldDefinition Definition = null!;
        public TypeReference EffectiveType = null!;

        public string Name => Definition.Name;
        public bool IsPublic => Definition.IsPublic;
        public bool IsInitOnly => Definition.IsInitOnly;
    }

    private sealed class MessageInfo
    {
        public TypeDefinition Type = null!;
        public string Namespace = "";
        public List<SerializableField> Fields = new();
    }

    // ====================================================================
    // 类型收集
    // ====================================================================

    private static List<MessageInfo> FindNetworkMessages(ModuleDefinition module)
    {
        List<MessageInfo> result = new();

        foreach (TypeDefinition type in GetAllTypes(module))
        {
            if (type.IsInterface) continue;
            if (type.IsAbstract) continue;

            if (!IsAccessible(type))
            {
                Console.WriteLine($"SKIPPED (not public): {type.FullName}");
                continue;
            }

            if (!IsNetworkMessage(type)) continue;

            if (type.HasGenericParameters)
            {
                Console.WriteLine($"WARNING: generic NetworkMessage skipped: {type.FullName}");
                continue;
            }

            List<SerializableField> fields = GetSerializableFields(type);

            SerializableField? badField = fields.FirstOrDefault(
                f => ContainsGenericParameter(f.EffectiveType));

            if (badField != null)
            {
                Console.WriteLine(
                    $"SKIPPED (unresolved generic parameter): {type.FullName}");
                Console.WriteLine(
                    $"      offending field: {badField.Name} : {badField.EffectiveType.FullName}");
                continue;
            }

            result.Add(new MessageInfo
            {
                Type = type,
                Namespace = GetEffectiveNamespace(type),
                Fields = fields
            });
        }

        return result
            .OrderBy(x => x.Namespace, StringComparer.Ordinal)
            .ThenBy(x => x.Type.FullName, StringComparer.Ordinal)
            .ToList();
    }

    private static HashSet<TypeDefinition> CollectDependencies(
        List<MessageInfo> messages,
        ModuleDefinition targetModule)
    {
        HashSet<TypeDefinition> result = new();
        Queue<TypeDefinition> queue = new();

        foreach (MessageInfo m in messages)
            queue.Enqueue(m.Type);

        while (queue.Count > 0)
        {
            TypeDefinition type = queue.Dequeue();

            if (!ShouldCopy(type, targetModule)) continue;
            if (!result.Add(type)) continue;

            // 基类
            if (type.BaseType != null)
                CollectFromRef(type.BaseType, targetModule, queue);

            // 接口
            foreach (InterfaceImplementation impl in type.Interfaces)
                CollectFromRef(impl.InterfaceType, targetModule, queue);

            // 字段类型
            foreach (FieldDefinition field in type.Fields)
            {
                if (field.IsStatic) continue;
                if (field.IsLiteral) continue;
                CollectFromRef(field.FieldType, targetModule, queue);
            }

            // 嵌套类型
            foreach (TypeDefinition nested in type.NestedTypes)
                queue.Enqueue(nested);

            // 泛型约束
            foreach (GenericParameter gp in type.GenericParameters)
                foreach (GenericParameterConstraint c in gp.Constraints)
                    CollectFromRef(c.ConstraintType, targetModule, queue);
        }

        return result;
    }

    private static void CollectFromRef(
        TypeReference type,
        ModuleDefinition targetModule,
        Queue<TypeDefinition> queue)
    {
        switch (type)
        {
            case ArrayType arr:
                CollectFromRef(arr.ElementType, targetModule, queue);
                return;

            case ByReferenceType bref:
                CollectFromRef(bref.ElementType, targetModule, queue);
                return;

            case PointerType ptr:
                CollectFromRef(ptr.ElementType, targetModule, queue);
                return;

            case GenericInstanceType gi:
                CollectFromRef(gi.ElementType, targetModule, queue);
                foreach (TypeReference a in gi.GenericArguments)
                    CollectFromRef(a, targetModule, queue);
                return;

            case GenericParameter:
                return;

            default:
                TypeDefinition? def = TryResolve(type);
                if (def != null && ShouldCopy(def, targetModule))
                    queue.Enqueue(def);
                return;
        }
    }

    private static bool ShouldCopy(TypeDefinition def, ModuleDefinition targetModule)
        => def.Module == targetModule;

    // ====================================================================
    // 复制类型定义
    // ====================================================================

    private static void GenerateCopiedTypes(
        string outputDirectory,
        HashSet<TypeDefinition> types,
        ModuleDefinition targetModule)
    {
        string rootDir = Path.Combine(outputDirectory, "_Messages");
        _ = Directory.CreateDirectory(rootDir);

        // 按类型名排序，稳定输出
        foreach (TypeDefinition type in types
                     .OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            // 只复制顶层类型，嵌套类型由外层统一生成
            if (type.IsNested) continue;

            string dir = GetCopiedTypeDirectory(rootDir, type);
            _ = Directory.CreateDirectory(dir);

            string fileName = GetSafeFileName(StripGenericTick(type.Name) + ".cs");
            string path = Path.Combine(dir, fileName);

            File.WriteAllText(
                path,
                GenerateCopiedTypeCode(type, targetModule),
                new UTF8Encoding(false));

            Console.WriteLine($"Copied type: {path}");
        }
    }

    private static string GetCopiedTypeDirectory(string rootDir, TypeDefinition type)
    {
        string ns = type.Namespace;
        if (string.IsNullOrEmpty(ns))
            return Path.Combine(rootDir, "_Global");

        string current = rootDir;
        foreach (string part in ns.Split('.'))
            current = Path.Combine(current, SanitizePathPart(part));

        return current;
    }

    private static string GenerateCopiedTypeCode(
        TypeDefinition type,
        ModuleDefinition targetModule)
    {
        StringBuilder sb = new();

        string mappedNs = MapNamespace(type.Namespace);

        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("// Do not modify manually.");
        sb.AppendLine("// Copied from target assembly — see --no-ref mode.");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using Mirror;");
        sb.AppendLine("using UnityEngine;");
        sb.AppendLine();
        sb.AppendLine($"namespace {mappedNs}");
        sb.AppendLine("{");

        if (type.IsEnum)
        {
            GenerateEnum(sb, type);
        }
        else
        {
            GenerateClassOrStruct(sb, type, targetModule);
        }

        sb.AppendLine("}");

        return sb.ToString();
    }

    private static void GenerateEnum(StringBuilder sb, TypeDefinition type)
    {
        string underlying = GetCSharpTypeName(GetEnumUnderlyingType(type));

        sb.AppendLine($"    public enum {StripGenericTick(type.Name)} : {underlying}");
        sb.AppendLine("    {");

        foreach (FieldDefinition field in type.Fields)
        {
            if (!field.IsLiteral) continue;
            if (field.Name == "value__") continue;

            string valueStr = FormatConstant(field.Constant);
            sb.AppendLine($"        {EscapeIdentifier(field.Name)} = {valueStr},");
        }

        sb.AppendLine("    }");
    }

    private static void GenerateClassOrStruct(
        StringBuilder sb,
        TypeDefinition type,
        ModuleDefinition targetModule)
    {
        string kind = type.IsValueType ? "struct" : "class";
        string name = StripGenericTick(type.Name);

        // 泛型参数
        string generics = "";
        if (type.HasGenericParameters)
        {
            generics = "<" + string.Join(
                ", ",
                type.GenericParameters.Select(p => p.Name)) + ">";
        }

        // 继承链
        List<string> bases = new();

        if (type.BaseType != null &&
            type.BaseType.FullName != "System.Object" &&
            type.BaseType.FullName != "System.ValueType")
        {
            bases.Add(GetCSharpTypeName(type.BaseType));
        }

        foreach (InterfaceImplementation impl in type.Interfaces)
            bases.Add(GetCSharpTypeName(impl.InterfaceType));

        string inheritance = bases.Count > 0
            ? " : " + string.Join(", ", bases)
            : "";

        sb.AppendLine($"    public {kind} {name}{generics}{inheritance}");
        sb.AppendLine("    {");

        // 字段
        bool anyField = false;
        foreach (FieldDefinition field in type.Fields)
        {
            if (field.IsStatic) continue;
            if (field.IsLiteral) continue;

            anyField = true;

            string fieldType = GetCSharpTypeName(field.FieldType);
            string fieldName = EscapeIdentifier(field.Name);

            // ★ 一律 public，去掉 readonly
            sb.AppendLine($"        public {fieldType} {fieldName};");
        }

        if (anyField)
            sb.AppendLine();

        // 无参构造函数（仅 class 需要）
        if (!type.IsValueType)
            sb.AppendLine($"        public {name}() {{ }}");

        // 嵌套类型
        foreach (TypeDefinition nested in type.NestedTypes)
        {
            sb.AppendLine();
            if (nested.IsEnum)
                GenerateNestedEnum(sb, nested);
            else
                GenerateNestedType(sb, nested, targetModule);
        }

        sb.AppendLine("    }");
    }

    private static void GenerateNestedEnum(StringBuilder sb, TypeDefinition type)
    {
        string underlying = GetCSharpTypeName(GetEnumUnderlyingType(type));

        sb.AppendLine($"        public enum {StripGenericTick(type.Name)} : {underlying}");
        sb.AppendLine("        {");

        foreach (FieldDefinition field in type.Fields)
        {
            if (!field.IsLiteral) continue;
            if (field.Name == "value__") continue;

            sb.AppendLine(
                $"            {EscapeIdentifier(field.Name)} = {FormatConstant(field.Constant)},");
        }

        sb.AppendLine("        }");
    }

    private static void GenerateNestedType(
        StringBuilder sb,
        TypeDefinition type,
        ModuleDefinition targetModule)
    {
        string kind = type.IsValueType ? "struct" : "class";
        string name = StripGenericTick(type.Name);

        string generics = "";
        if (type.HasGenericParameters)
            generics = "<" + string.Join(", ", type.GenericParameters.Select(p => p.Name)) + ">";

        List<string> bases = new();
        if (type.BaseType != null &&
            type.BaseType.FullName != "System.Object" &&
            type.BaseType.FullName != "System.ValueType")
            bases.Add(GetCSharpTypeName(type.BaseType));

        foreach (InterfaceImplementation impl in type.Interfaces)
            bases.Add(GetCSharpTypeName(impl.InterfaceType));

        string inheritance = bases.Count > 0 ? " : " + string.Join(", ", bases) : "";

        sb.AppendLine($"        public {kind} {name}{generics}{inheritance}");
        sb.AppendLine("        {");

        foreach (FieldDefinition field in type.Fields)
        {
            if (field.IsStatic) continue;
            if (field.IsLiteral) continue;

            sb.AppendLine(
                $"            public {GetCSharpTypeName(field.FieldType)} {EscapeIdentifier(field.Name)};");
        }

        if (!type.IsValueType)
            sb.AppendLine($"            public {name}() {{ }}");

        sb.AppendLine("        }");
    }

    // ====================================================================
    // 可访问性 / 泛型参数 / 字段
    // ====================================================================

    private static bool IsAccessible(TypeDefinition type)
    {
        TypeDefinition? current = type;

        while (current != null)
        {
            if (current.IsNested)
            {
                if (!current.IsNestedPublic) return false;
            }
            else
            {
                if (!current.IsPublic) return false;
            }

            current = current.DeclaringType;
        }

        return true;
    }

    private static bool ContainsGenericParameter(TypeReference type)
    {
        switch (type)
        {
            case GenericParameter:
                return true;

            case ByReferenceType bref:
                return ContainsGenericParameter(bref.ElementType);

            case PointerType ptr:
                return ContainsGenericParameter(ptr.ElementType);

            case ArrayType arr:
                return ContainsGenericParameter(arr.ElementType);

            case GenericInstanceType gi:
                foreach (TypeReference arg in gi.GenericArguments)
                    if (ContainsGenericParameter(arg)) return true;
                return false;

            default:
                return false;
        }
    }

    private static Dictionary<string, TypeReference> BuildGenericMap(
        TypeDefinition def, TypeReference typeRef)
    {
        Dictionary<string, TypeReference> map = new(StringComparer.Ordinal);

        if (typeRef is GenericInstanceType gi &&
            gi.ElementType.Resolve() == def)
        {
            IList<GenericParameter> gpList = def.GenericParameters;
            IList<TypeReference> gaList = gi.GenericArguments;

            int n = Math.Min(gpList.Count, gaList.Count);
            for (int i = 0; i < n; i++)
                map[gpList[i].FullName] = gaList[i];
        }

        return map;
    }

    private static TypeReference SubstituteGenerics(
        TypeReference type,
        Dictionary<string, TypeReference> map)
    {
        if (map.Count == 0) return type;

        switch (type)
        {
            case GenericParameter gp:
                return map.TryGetValue(gp.FullName, out TypeReference? rep) ? rep : type;

            case ArrayType arr:
                {
                    TypeReference elem = SubstituteGenerics(arr.ElementType, map);
                    if (ReferenceEquals(elem, arr.ElementType)) return arr;

                    return arr.IsVector
                        ? new ArrayType(elem)
                        : new ArrayType(elem, arr.Rank);
                }

            case ByReferenceType bref:
                {
                    TypeReference elem = SubstituteGenerics(bref.ElementType, map);
                    return ReferenceEquals(elem, bref.ElementType)
                        ? bref
                        : new ByReferenceType(elem);
                }

            case PointerType ptr:
                {
                    TypeReference elem = SubstituteGenerics(ptr.ElementType, map);
                    return ReferenceEquals(elem, ptr.ElementType)
                        ? ptr
                        : new PointerType(elem);
                }

            case GenericInstanceType gi:
                {
                    bool changed = false;
                    TypeReference[] newArgs = new TypeReference[gi.GenericArguments.Count];

                    for (int i = 0; i < gi.GenericArguments.Count; i++)
                    {
                        newArgs[i] = SubstituteGenerics(gi.GenericArguments[i], map);
                        if (!ReferenceEquals(newArgs[i], gi.GenericArguments[i]))
                            changed = true;
                    }

                    if (!changed) return gi;

                    GenericInstanceType result = new(gi.ElementType);
                    foreach (TypeReference a in newArgs)
                        result.GenericArguments.Add(a);

                    return result;
                }

            default:
                return type;
        }
    }

    private static List<SerializableField> GetSerializableFields(TypeDefinition type)
    {
        List<TypeReference> chain = new();
        TypeReference? currentRef = type;

        while (currentRef != null)
        {
            chain.Add(currentRef);

            TypeDefinition? currentDef = TryResolve(currentRef);
            if (currentDef?.BaseType == null) break;

            TypeReference baseRef = currentDef.BaseType;

            if (currentRef is GenericInstanceType currGi)
            {
                Dictionary<string, TypeReference> m =
                    BuildGenericMap(currentDef, currGi);

                if (m.Count > 0)
                    baseRef = SubstituteGenerics(baseRef, m);
            }

            currentRef = baseRef;

            TypeDefinition? baseDef = TryResolve(currentRef);
            if (baseDef?.FullName is "System.Object" or "System.ValueType")
                break;
        }

        chain.Reverse();

        List<SerializableField> result = new();

        foreach (TypeReference typeRef in chain)
        {
            TypeDefinition? def = TryResolve(typeRef);
            if (def == null) continue;
            if (def.FullName is "System.Object" or "System.ValueType") continue;

            Dictionary<string, TypeReference> map = BuildGenericMap(def, typeRef);

            foreach (FieldDefinition field in def.Fields)
            {
                if (field.IsStatic) continue;
                if (field.IsLiteral) continue;
                if (field.IsNotSerialized) continue;

                if (field.Name.StartsWith("<") &&
                    field.Name.Contains(">k__BackingField"))
                    continue;

                TypeReference effectiveType = map.Count > 0
                    ? SubstituteGenerics(field.FieldType, map)
                    : field.FieldType;

                // ★ 跳过委托类型字段（Mirror 不支持序列化 Func / Action）
                if (IsDelegateType(effectiveType))
                    continue;

                result.Add(new SerializableField
                {
                    Definition = field,
                    EffectiveType = effectiveType
                });
            }
        }

        return result;
    }

    private static bool IsDelegateType(TypeReference type)
    {
        TypeDefinition? def = TryResolve(type);
        if (def == null) return false;

        TypeDefinition? cur = def;
        while (cur != null)
        {
            if (cur.FullName == "System.Delegate") return true;
            if (cur.FullName == "System.MulticastDelegate") return true;

            if (cur.BaseType == null) break;
            cur = TryResolve(cur.BaseType);
        }

        return false;
    }

    private static string GetEffectiveNamespace(TypeDefinition type)
    {
        TypeDefinition? current = type;

        while (current != null)
        {
            if (!string.IsNullOrEmpty(current.Namespace))
                return current.Namespace;

            current = current.DeclaringType;
        }

        return "";
    }

    private static IEnumerable<TypeDefinition> GetAllTypes(ModuleDefinition module)
    {
        foreach (TypeDefinition type in module.Types)
            foreach (TypeDefinition nested in GetAllTypes(type))
                yield return nested;
    }

    private static IEnumerable<TypeDefinition> GetAllTypes(TypeDefinition type)
    {
        yield return type;

        foreach (TypeDefinition nested in type.NestedTypes)
            foreach (TypeDefinition child in GetAllTypes(nested))
                yield return child;
    }

    private static bool IsNetworkMessage(TypeDefinition type)
    {
        HashSet<string> visited = new(StringComparer.Ordinal);
        return IsNetworkMessage(type, visited);
    }

    private static bool IsNetworkMessage(TypeDefinition type, HashSet<string> visited)
    {
        if (!visited.Add(type.FullName)) return false;

        foreach (InterfaceImplementation implementation in type.Interfaces)
        {
            TypeReference interfaceType = implementation.InterfaceType;

            if (interfaceType.FullName == NetworkMessageFullName)
                return true;

            try
            {
                TypeDefinition? definition = interfaceType.Resolve();
                if (definition != null && IsNetworkMessage(definition, visited))
                    return true;
            }
            catch { }
        }

        if (type.BaseType != null)
        {
            try
            {
                TypeDefinition? baseType = type.BaseType.Resolve();
                if (baseType != null && IsNetworkMessage(baseType, visited))
                    return true;
            }
            catch { }
        }

        return false;
    }

    // ====================================================================
    // 生成消息 Serializer
    // ====================================================================

    private static void GenerateMessageFiles(
        string outputDirectory,
        List<MessageInfo> messages)
    {
        foreach (MessageInfo message in messages)
        {
            string directory = GetNamespaceDirectory(outputDirectory, message.Namespace);
            _ = Directory.CreateDirectory(directory);

            string fileName = GetSafeFileName(
                GetTypeFileName(message.Type) + ".Serialization.cs");

            string path = Path.Combine(directory, fileName);

            File.WriteAllText(
                path,
                GenerateMessageCode(message),
                new UTF8Encoding(false));

            Console.WriteLine($"Generated: {path}");
        }
    }

    private static string GetNamespaceDirectory(string outputDirectory, string @namespace)
    {
        if (string.IsNullOrWhiteSpace(@namespace))
            return Path.Combine(outputDirectory, "_Global");

        string[] parts = @namespace.Split('.');
        string current = outputDirectory;

        foreach (string part in parts)
            current = Path.Combine(current, SanitizePathPart(part));

        return current;
    }

    private static string SafeFieldSuffix(SerializableField field)
        => SanitizeIdentifier(field.Name);

    private static string GenerateMessageCode(MessageInfo message)
    {
        StringBuilder sb = new();

        string typeName = GetCSharpTypeName(message.Type);
        string serializerClass = GetSerializerClassName(message.Type);

        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("// Do not modify manually.");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Reflection;");
        sb.AppendLine("using System.Reflection.Emit;");
        sb.AppendLine("using Mirror;");
        sb.AppendLine();
        sb.AppendLine("namespace GeneratedNetworkSerialization");
        sb.AppendLine("{");
        sb.AppendLine($"    public static class {serializerClass}");
        sb.AppendLine("    {");

        if (_noRef)
        {
            GenerateNoRefSerializerBody(sb, message, typeName);
        }
        else
        {
            GenerateDefaultSerializerBody(sb, message, typeName);
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        return sb.ToString();
    }

    // ---------- --no-ref 模式：直接 public 字段访问 ----------

    private static void GenerateNoRefSerializerBody(
        StringBuilder sb,
        MessageInfo message,
        string typeName)
    {
        // Serialize
        sb.AppendLine("        public static void Serialize(");
        sb.AppendLine($"            this {typeName} mes,");
        sb.AppendLine("            ref NetworkWriter w)");
        sb.AppendLine("        {");

        if (message.Fields.Count == 0)
            sb.AppendLine("            // No serializable fields");

        foreach (SerializableField field in message.Fields)
        {
            string access = $"mes.{EscapeIdentifier(field.Name)}";
            string expr = GenerateWriteExpression(access, field.EffectiveType);
            sb.AppendLine($"            {expr}");
        }

        sb.AppendLine("        }");
        sb.AppendLine();

        // Deserialize
        sb.AppendLine("        public static void Deserialize(");
        sb.AppendLine("            ref NetworkReader r,");
        sb.AppendLine($"            ref {typeName} mes)");
        sb.AppendLine("        {");

        if (message.Fields.Count == 0)
            sb.AppendLine("            // No serializable fields");

        foreach (SerializableField field in message.Fields)
        {
            string readExpr = GenerateReadValueExpression(field.EffectiveType);
            sb.AppendLine(
                $"            mes.{EscapeIdentifier(field.Name)} = {readExpr};");
        }

        sb.AppendLine("        }");
    }

    // ---------- 默认模式：委托 getter / setter ----------

    private static void GenerateDefaultSerializerBody(
        StringBuilder sb,
        MessageInfo message,
        string typeName)
    {
        bool anyNeedsGetter = false;
        bool anyNeedsSetter = false;

        foreach (SerializableField field in message.Fields)
        {
            if (!field.IsPublic) anyNeedsGetter = true;
            if (!field.IsPublic || field.IsInitOnly) anyNeedsSetter = true;
        }

        foreach (SerializableField field in message.Fields)
        {
            string fieldTypeCs = GetCSharpTypeName(field.EffectiveType);
            string suffix = SafeFieldSuffix(field);

            bool needGetter = !field.IsPublic;
            bool needSetter = !field.IsPublic || field.IsInitOnly;

            if (needGetter)
            {
                sb.AppendLine(
                    $"        private static readonly FieldGetter<{typeName}, {fieldTypeCs}> _get_{suffix} =");
                sb.AppendLine(
                    $"            BuildGetter<{typeName}, {fieldTypeCs}>(\"{field.Name}\");");
                sb.AppendLine();
            }

            if (needSetter)
            {
                sb.AppendLine(
                    $"        private static readonly FieldSetter<{typeName}, {fieldTypeCs}> _set_{suffix} =");
                sb.AppendLine(
                    $"            BuildSetter<{typeName}, {fieldTypeCs}>(\"{field.Name}\");");
                sb.AppendLine();
            }
        }

        // Serialize
        sb.AppendLine("        public static void Serialize(");
        sb.AppendLine($"            this {typeName} mes,");
        sb.AppendLine("            ref NetworkWriter w)");
        sb.AppendLine("        {");

        if (message.Fields.Count == 0)
            sb.AppendLine("            // No serializable fields");

        foreach (SerializableField field in message.Fields)
        {
            string suffix = SafeFieldSuffix(field);

            string access = field.IsPublic
                ? $"mes.{EscapeIdentifier(field.Name)}"
                : $"_get_{suffix}(ref mes)";

            string expr = GenerateWriteExpression(access, field.EffectiveType);
            sb.AppendLine($"            {expr}");
        }

        sb.AppendLine("        }");
        sb.AppendLine();

        // Deserialize
        sb.AppendLine("        public static void Deserialize(");
        sb.AppendLine("            ref NetworkReader r,");
        sb.AppendLine($"            ref {typeName} mes)");
        sb.AppendLine("        {");

        if (message.Fields.Count == 0)
            sb.AppendLine("            // No serializable fields");

        foreach (SerializableField field in message.Fields)
        {
            string suffix = SafeFieldSuffix(field);
            string readExpr = GenerateReadValueExpression(field.EffectiveType);

            if (field.IsPublic && !field.IsInitOnly)
            {
                sb.AppendLine(
                    $"            mes.{EscapeIdentifier(field.Name)} = {readExpr};");
            }
            else
            {
                sb.AppendLine(
                    $"            _set_{suffix}(ref mes, {readExpr});");
            }
        }

        sb.AppendLine("        }");
        sb.AppendLine();

        // 内嵌 helper
        if (anyNeedsGetter || anyNeedsSetter)
        {
            sb.AppendLine("        // ------------------------------------------------------------");
            sb.AppendLine("        // Inlined field accessors. Zero-reflection at runtime.");
            sb.AppendLine("        // ------------------------------------------------------------");
            sb.AppendLine();

            if (anyNeedsGetter)
                sb.AppendLine(
                    "        private delegate TField FieldGetter<TInstance, TField>(ref TInstance instance);");

            if (anyNeedsSetter)
                sb.AppendLine(
                    "        private delegate void   FieldSetter<TInstance, TField>(ref TInstance instance, TField value);");

            sb.AppendLine();

            if (anyNeedsGetter)
            {
                sb.AppendLine("        private static FieldGetter<TInstance, TField> BuildGetter<TInstance, TField>(string fieldName)");
                sb.AppendLine("        {");
                sb.AppendLine("            FieldInfo field = typeof(TInstance).GetField(");
                sb.AppendLine("                fieldName,");
                sb.AppendLine("                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);");
                sb.AppendLine();
                sb.AppendLine("            if (field == null)");
                sb.AppendLine("                throw new MissingFieldException(typeof(TInstance).FullName, fieldName);");
                sb.AppendLine();
                sb.AppendLine("            DynamicMethod dm = new(");
                sb.AppendLine("                name: \"Get_\" + typeof(TInstance).FullName + \"_\" + fieldName,");
                sb.AppendLine("                returnType: typeof(TField),");
                sb.AppendLine("                parameterTypes: new[] { typeof(TInstance).MakeByRefType() },");
                sb.AppendLine("                m: typeof(TInstance).Module,");
                sb.AppendLine("                skipVisibility: true);");
                sb.AppendLine();
                sb.AppendLine("            ILGenerator il = dm.GetILGenerator();");
                sb.AppendLine("            il.Emit(OpCodes.Ldarg_0);");
                sb.AppendLine("            il.Emit(OpCodes.Ldfld, field);");
                sb.AppendLine("            il.Emit(OpCodes.Ret);");
                sb.AppendLine();
                sb.AppendLine("            return (FieldGetter<TInstance, TField>)dm.CreateDelegate(");
                sb.AppendLine("                typeof(FieldGetter<TInstance, TField>));");
                sb.AppendLine("        }");
                sb.AppendLine();
            }

            if (anyNeedsSetter)
            {
                sb.AppendLine("        private static FieldSetter<TInstance, TField> BuildSetter<TInstance, TField>(string fieldName)");
                sb.AppendLine("        {");
                sb.AppendLine("            FieldInfo field = typeof(TInstance).GetField(");
                sb.AppendLine("                fieldName,");
                sb.AppendLine("                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);");
                sb.AppendLine();
                sb.AppendLine("            if (field == null)");
                sb.AppendLine("                throw new MissingFieldException(typeof(TInstance).FullName, fieldName);");
                sb.AppendLine();
                sb.AppendLine("            DynamicMethod dm = new(");
                sb.AppendLine("                name: \"Set_\" + typeof(TInstance).FullName + \"_\" + fieldName,");
                sb.AppendLine("                returnType: typeof(void),");
                sb.AppendLine("                parameterTypes: new[] { typeof(TInstance).MakeByRefType(), typeof(TField) },");
                sb.AppendLine("                m: typeof(TInstance).Module,");
                sb.AppendLine("                skipVisibility: true);");
                sb.AppendLine();
                sb.AppendLine("            ILGenerator il = dm.GetILGenerator();");
                sb.AppendLine("            il.Emit(OpCodes.Ldarg_0);");
                sb.AppendLine("            il.Emit(OpCodes.Ldarg_1);");
                sb.AppendLine("            il.Emit(OpCodes.Stfld, field);");
                sb.AppendLine("            il.Emit(OpCodes.Ret);");
                sb.AppendLine();
                sb.AppendLine("            return (FieldSetter<TInstance, TField>)dm.CreateDelegate(");
                sb.AppendLine("                typeof(FieldSetter<TInstance, TField>));");
                sb.AppendLine("        }");
                sb.AppendLine();
            }
        }
    }

    // ====================================================================
    // Dispatcher
    // ====================================================================

    private static void GenerateDispatcherFile(
        string outputDirectory,
        List<MessageInfo> messages)
    {
        string path = Path.Combine(
            outputDirectory,
            "GeneratedNetworkMessageExtensions.cs");

        StringBuilder sb = new();

        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("// Do not modify manually.");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine("using Mirror;");
        sb.AppendLine();
        sb.AppendLine("namespace GeneratedNetworkSerialization");
        sb.AppendLine("{");
        sb.AppendLine("    public static class GeneratedNetworkMessageExtensions");
        sb.AppendLine("    {");

        // Serialize<T>
        sb.AppendLine("        public static void Serialize<T>(");
        sb.AppendLine("            this T mes,");
        sb.AppendLine("            ref NetworkWriter w)");
        sb.AppendLine("        {");

        foreach (MessageInfo message in messages)
        {
            string typeName = GetCSharpTypeName(message.Type);
            string serializer = GetSerializerClassName(message.Type);

            sb.AppendLine($"            if (typeof(T) == typeof({typeName}))");
            sb.AppendLine("            {");
            sb.AppendLine($"                {serializer}.Serialize(({typeName})(object)mes!, ref w);");
            sb.AppendLine("                return;");
            sb.AppendLine("            }");
            sb.AppendLine();
        }

        sb.AppendLine("            throw new InvalidOperationException(");
        sb.AppendLine("                $\"Unsupported NetworkMessage type: {typeof(T).FullName}\");");
        sb.AppendLine("        }");
        sb.AppendLine();

        // Serialize(NetworkMessage)
        sb.AppendLine("        public static void Serialize(");
        sb.AppendLine("            this Mirror.NetworkMessage mes,");
        sb.AppendLine("            ref NetworkWriter w)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (mes == null)");
        sb.AppendLine("                throw new ArgumentNullException(nameof(mes));");
        sb.AppendLine();
        sb.AppendLine("            Type messageType = mes.GetType();");
        sb.AppendLine();

        foreach (MessageInfo message in messages)
        {
            string typeName = GetCSharpTypeName(message.Type);
            string serializer = GetSerializerClassName(message.Type);

            sb.AppendLine($"            if (messageType == typeof({typeName}))");
            sb.AppendLine("            {");
            sb.AppendLine($"                {serializer}.Serialize(({typeName})mes, ref w);");
            sb.AppendLine("                return;");
            sb.AppendLine("            }");
            sb.AppendLine();
        }

        sb.AppendLine("            throw new InvalidOperationException(");
        sb.AppendLine("                $\"Unsupported NetworkMessage type: {messageType.FullName}\");");
        sb.AppendLine("        }");
        sb.AppendLine();

        // Deserialize<T>
        sb.AppendLine("        public static T Deserialize<T>(");
        sb.AppendLine("            ref NetworkReader r)");
        sb.AppendLine("            where T : struct, Mirror.NetworkMessage");
        sb.AppendLine("        {");

        foreach (MessageInfo message in messages)
        {
            string typeName = GetCSharpTypeName(message.Type);
            string serializer = GetSerializerClassName(message.Type);

            sb.AppendLine($"            if (typeof(T) == typeof({typeName}))");
            sb.AppendLine("            {");
            sb.AppendLine($"                {typeName} mes = default;");
            sb.AppendLine($"                {serializer}.Deserialize(ref r, ref mes);");
            sb.AppendLine();
            sb.AppendLine("                return (T)(object)mes;");
            sb.AppendLine("            }");
            sb.AppendLine();
        }

        sb.AppendLine("            throw new InvalidOperationException(");
        sb.AppendLine("                $\"Unsupported NetworkMessage type: {typeof(T).FullName}\");");
        sb.AppendLine("        }");
        sb.AppendLine();

        // Deserialize(Type)
        sb.AppendLine("        public static Mirror.NetworkMessage Deserialize(");
        sb.AppendLine("            Type messageType,");
        sb.AppendLine("            ref NetworkReader r)");
        sb.AppendLine("        {");
        sb.AppendLine("            if (messageType == null)");
        sb.AppendLine("                throw new ArgumentNullException(nameof(messageType));");
        sb.AppendLine();

        foreach (MessageInfo message in messages)
        {
            string typeName = GetCSharpTypeName(message.Type);
            string serializer = GetSerializerClassName(message.Type);

            sb.AppendLine($"            if (messageType == typeof({typeName}))");
            sb.AppendLine("            {");
            sb.AppendLine($"                {typeName} mes = default;");
            sb.AppendLine($"                {serializer}.Deserialize(ref r, ref mes);");
            sb.AppendLine("                return mes;");
            sb.AppendLine("            }");
            sb.AppendLine();
        }

        sb.AppendLine("            throw new InvalidOperationException(");
        sb.AppendLine("                $\"Unsupported NetworkMessage type: {messageType.FullName}\");");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("    }");
        sb.AppendLine("}");

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"Generated: {path}");
    }

    // ====================================================================
    // 表达式生成
    // ====================================================================

    private static string GenerateWriteExpression(string value, TypeReference type)
    {
        TypeDefinition? definition = TryResolve(type);
        if (definition?.IsEnum == true)
        {
            TypeReference underlying = GetEnumUnderlyingType(definition);
            string call = GenerateWriteScalarCall(
                $"(({GetCSharpTypeName(underlying)})({value}))", underlying);
            return call;
        }

        if (type is ArrayType array &&
            array.IsVector &&
            array.ElementType.FullName == "System.Byte")
        {
            return $"w.WriteBytesAndSize({value});";
        }

        if (type is ArrayType array2)
        {
            if (!array2.IsVector)
                throw new NotSupportedException(
                    $"Multidimensional array is not supported: {type.FullName}");

            string elementType = GetCSharpTypeName(array2.ElementType);
            return $"w.WriteArray<{elementType}>({value});";
        }

        if (TryGetNullableArgument(type, out TypeReference? underlyingNullable))
        {
            if (ScalarWriteMethods.TryGetValue(
                    underlyingNullable!.FullName, out string? m))
            {
                return $"w.{m}Nullable({value});";
            }
        }

        if (IsGenericType(type, "System.ArraySegment`1"))
        {
            string elem = GetGenericArgument(type, 0);
            if (elem == "byte")
                return $"w.WriteArraySegmentAndSize({value});";

            return $"w.WriteArraySegment<{elem}>({value});";
        }

        if (IsGenericType(type, "System.Collections.Generic.List`1"))
            return $"w.WriteList({value});";

        if (IsGenericType(type, "System.Collections.Generic.HashSet`1"))
            return $"w.WriteHashSet({value});";

        if (ScalarWriteMethods.TryGetValue(type.FullName, out string? method))
            return $"w.{method}({value});";

        string csharpType = GetCSharpTypeName(type);
        return $"w.Write<{csharpType}>({value});";
    }

    private static string GenerateWriteScalarCall(string value, TypeReference type)
    {
        if (ScalarWriteMethods.TryGetValue(type.FullName, out string? m))
            return $"w.{m}({value});";

        return $"w.Write({value});";
    }

    private static string GenerateReadValueExpression(TypeReference type)
    {
        TypeDefinition? definition = TryResolve(type);
        if (definition?.IsEnum == true)
        {
            TypeReference underlying = GetEnumUnderlyingType(definition);
            string enumType = GetCSharpTypeName(type);
            string call = GenerateReadScalarCall(underlying);
            return $"({enumType})({call})";
        }

        if (type is ArrayType array &&
            array.IsVector &&
            array.ElementType.FullName == "System.Byte")
        {
            return "r.ReadBytesAndSize()";
        }

        if (type is ArrayType array2)
        {
            if (!array2.IsVector)
                throw new NotSupportedException(
                    $"Multidimensional array is not supported: {type.FullName}");

            string elementType = GetCSharpTypeName(array2.ElementType);
            return $"r.ReadArray<{elementType}>()";
        }

        if (TryGetNullableArgument(type, out TypeReference? underlyingNullable))
        {
            if (ScalarReadMethods.TryGetValue(
                    underlyingNullable!.FullName, out string? m))
            {
                return $"r.{m}Nullable()";
            }
        }

        if (IsGenericType(type, "System.ArraySegment`1"))
        {
            string elem = GetGenericArgument(type, 0);
            if (elem == "byte")
                return "r.ReadArraySegmentAndSize()";

            return $"r.ReadArraySegment<{elem}>()";
        }

        if (IsGenericType(type, "System.Collections.Generic.List`1"))
        {
            string elementType = GetGenericArgument(type, 0);
            return $"r.ReadList<{elementType}>()";
        }

        if (IsGenericType(type, "System.Collections.Generic.HashSet`1"))
        {
            string elementType = GetGenericArgument(type, 0);
            return $"r.ReadHashSet<{elementType}>()";
        }

        if (ScalarReadMethods.TryGetValue(type.FullName, out string? method))
            return $"r.{method}()";

        string csharpType = GetCSharpTypeName(type);
        return $"r.Read<{csharpType}>()";
    }

    private static string GenerateReadScalarCall(TypeReference type)
    {
        if (ScalarReadMethods.TryGetValue(type.FullName, out string? m))
            return $"r.{m}()";

        return $"r.Read<{GetCSharpTypeName(type)}>()";
    }

    private static bool TryGetNullableArgument(
        TypeReference type, out TypeReference? underlying)
    {
        if (type is GenericInstanceType gi &&
            gi.ElementType.FullName == "System.Nullable`1" &&
            gi.GenericArguments.Count == 1)
        {
            underlying = gi.GenericArguments[0];
            return true;
        }

        underlying = null;
        return false;
    }

    private static TypeReference GetEnumUnderlyingType(TypeDefinition enumType)
    {
        foreach (FieldDefinition field in enumType.Fields)
            if (!field.IsStatic)
                return field.FieldType;

        throw new InvalidOperationException(
            $"Enum underlying field not found: {enumType.FullName}");
    }

    private static TypeDefinition? TryResolve(TypeReference type)
    {
        try { return type.Resolve(); }
        catch { return null; }
    }

    private static bool IsGenericType(TypeReference type, string fullName)
        => type is GenericInstanceType g && g.ElementType.FullName == fullName;

    private static string GetGenericArgument(TypeReference type, int index)
    {
        if (type is not GenericInstanceType generic)
            throw new InvalidOperationException($"Expected generic type: {type.FullName}");

        if (index < 0 || index >= generic.GenericArguments.Count)
            throw new ArgumentOutOfRangeException(nameof(index));

        return GetCSharpTypeName(generic.GenericArguments[index]);
    }

    // ====================================================================
    // 类型名映射
    // ====================================================================

    private static string GetCSharpTypeName(TypeReference type)
    {
        if (type is ByReferenceType byReference)
            return GetCSharpTypeName(byReference.ElementType) + "&";

        if (type is PointerType pointer)
            return GetCSharpTypeName(pointer.ElementType) + "*";

        if (type is ArrayType array)
        {
            string element = GetCSharpTypeName(array.ElementType);
            return array.IsVector
                ? element + "[]"
                : element + "[" + new string(',', array.Rank - 1) + "]";
        }

        switch (type.FullName)
        {
            case "System.Void": return "void";
            case "System.Boolean": return "bool";
            case "System.Byte": return "byte";
            case "System.SByte": return "sbyte";
            case "System.Char": return "char";
            case "System.Decimal": return "decimal";
            case "System.Double": return "double";
            case "System.Single": return "float";
            case "System.Int16": return "short";
            case "System.UInt16": return "ushort";
            case "System.Int32": return "int";
            case "System.UInt32": return "uint";
            case "System.Int64": return "long";
            case "System.UInt64": return "ulong";
            case "System.String": return "string";
            case "System.Object": return "object";
            case "System.IntPtr": return "nint";
            case "System.UIntPtr": return "nuint";
        }

        if (type is GenericInstanceType generic)
        {
            string baseName = GetMappedTypeName(generic.ElementType);
            string args = string.Join(
                ", ",
                generic.GenericArguments.Select(GetCSharpTypeName));

            return "global::" + baseName + "<" + args + ">";
        }

        if (type is GenericParameter parameter)
            return parameter.Name;

        return "global::" + GetMappedTypeName(type);
    }

    private static string GetMappedTypeName(TypeReference type)
    {
        if (!_noRef)
            return type.FullName.Replace("/", ".");

        TypeDefinition? def = TryResolve(type);
        if (def == null)
            return type.FullName.Replace("/", ".");

        if (def.Module != _targetModule)
            return type.FullName.Replace("/", ".");

        return MappedFullName(def);
    }

    private static string MappedFullName(TypeDefinition def)
    {
        List<string> names = new();
        string? ns = null;

        TypeDefinition? cur = def;
        while (cur != null)
        {
            string n = StripGenericTick(cur.Name);
            names.Add(n);
            if (ns == null && !string.IsNullOrEmpty(cur.Namespace))
                ns = cur.Namespace;
            cur = cur.DeclaringType;
        }

        names.Reverse();

        string nspart = string.IsNullOrEmpty(ns) ? "_Global" : ns;
        return "GeneratedNetworkSerialization.Messages." + nspart + "." +
               string.Join(".", names);
    }

    private static string MapNamespace(string ns)
    {
        if (string.IsNullOrEmpty(ns))
            return "GeneratedNetworkSerialization.Messages._Global";

        return "GeneratedNetworkSerialization.Messages." + ns;
    }

    private static string StripGenericTick(string name)
    {
        int idx = name.IndexOf('`');
        return idx >= 0 ? name.Substring(0, idx) : name;
    }

    private static string GetSerializerClassName(TypeDefinition type)
    {
        string value = type.FullName
            .Replace("/", "_")
            .Replace(".", "_")
            .Replace("+", "_");

        return "Serializer_" + SanitizeIdentifier(value);
    }

    private static string GetTypeFileName(TypeDefinition type)
    {
        Stack<string> names = new();
        TypeDefinition? current = type;

        while (current != null)
        {
            names.Push(StripGenericTick(current.Name));
            current = current.DeclaringType;
        }

        return string.Join("_", names);
    }

    // ====================================================================
    // 常量格式化
    // ====================================================================

    private static string FormatConstant(object? value)
    {
        if (value == null) return "0";

        switch (value)
        {
            case bool b: return b ? "true" : "false";
            case byte b: return b.ToString();
            case sbyte s: return s.ToString();
            case short s: return s.ToString();
            case ushort u: return u.ToString();
            case int i: return i.ToString();
            case uint u: return u + "u";
            case long l: return l + "L";
            case ulong u: return u + "UL";
            case char c: return "'" + EscapeChar(c) + "'";
            case string s: return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            case float f: return f.ToString(System.Globalization.CultureInfo.InvariantCulture) + "f";
            case double d: return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
            default: return value.ToString() ?? "0";
        }
    }

    private static string EscapeChar(char c)
    {
        return c switch
        {
            '\'' => "\\'",
            '\\' => "\\\\",
            '\n' => "\\n",
            '\r' => "\\r",
            '\t' => "\\t",
            _ => c.ToString(),
        };
    }

    // ====================================================================
    // 标识符
    // ====================================================================

    private static readonly HashSet<string> CSharpKeywords = new(
        new[]
        {
            "abstract","as","base","bool","break","byte","case","catch","char",
            "checked","class","const","continue","decimal","default","delegate",
            "do","double","else","enum","event","explicit","extern","false",
            "finally","fixed","float","for","foreach","goto","if","implicit",
            "in","int","interface","internal","is","lock","long","namespace",
            "new","null","object","operator","out","override","params","private",
            "protected","public","readonly","ref","return","sbyte","sealed",
            "short","sizeof","stackalloc","static","string","struct","switch",
            "this","throw","true","try","typeof","uint","ulong","unchecked",
            "unsafe","ushort","using","virtual","void","volatile","while"
        },
        StringComparer.Ordinal);

    private static string EscapeIdentifier(string value)
        => CSharpKeywords.Contains(value) ? "@" + value : value;

    private static string SanitizeIdentifier(string value)
    {
        if (string.IsNullOrEmpty(value)) return "_";

        StringBuilder sb = new();

        if (!(char.IsLetter(value[0]) || value[0] == '_'))
            _ = sb.Append('_');

        foreach (char c in value)
            _ = char.IsLetterOrDigit(c) || c == '_'
                ? sb.Append(c)
                : sb.Append('_');

        return sb.ToString();
    }

    private static string SanitizePathPart(string value)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            value = value.Replace(c, '_');

        return value;
    }

    private static string GetSafeFileName(string value)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            value = value.Replace(c, '_');

        return value;
    }
}

// ========================================================================
// Assembly Resolver
// ========================================================================

internal sealed class MultiAssemblyResolver : DefaultAssemblyResolver
{
    private readonly Dictionary<string, string> paths =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, AssemblyDefinition> loaded =
        new(StringComparer.OrdinalIgnoreCase);

    public void RegisterPath(string path)
    {
        path = Path.GetFullPath(path);

        if (!File.Exists(path)) return;

        string fileName = Path.GetFileNameWithoutExtension(path);
        paths[fileName] = path;

        try
        {
            AssemblyName assemblyName = AssemblyName.GetAssemblyName(path);

            if (!string.IsNullOrWhiteSpace(assemblyName.Name))
                paths[assemblyName.Name!] = path;
        }
        catch
        {
            // ignore
        }
    }

    public override AssemblyDefinition Resolve(AssemblyNameReference name)
    {
        if (loaded.TryGetValue(name.Name, out AssemblyDefinition? existing))
            return existing;

        if (paths.TryGetValue(name.Name, out string? path))
        {
            AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(
                path,
                new ReaderParameters
                {
                    AssemblyResolver = this,
                    ReadSymbols = false
                });

            loaded[name.Name] = assembly;
            return assembly;
        }

        return base.Resolve(name);
    }
}
