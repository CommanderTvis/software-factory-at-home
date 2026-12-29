// Пары «IL и машинный код» для verified/translation, строка на метод: SFAH_DIRECT_PAIRS=файл. Формат описан там же в README.md.
// Исключение или помощник за каждым перемещением называет сам символ, а не генератор. Последнее поле нужно только обзору:
// в нём признаки метода и всех тел, которые генератор встроил.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal static class PairExporter
    {
        private static readonly StreamWriter s_file = Environment.GetEnvironmentVariable("SFAH_DIRECT_PAIRS") is { Length: > 0 } path ? new StreamWriter(path) { AutoFlush = true } : null;
        private static readonly Lock s_lock = new();
        [ThreadStatic] private static MethodDesc t_root;
        [ThreadStatic] private static List<MethodIL> t_bodies;
        [ThreadStatic] private static MethodIL t_il;

        /// <summary>Генератор начал метод root с этим IL.</summary>
        public static void Begin(MethodDesc root, MethodIL il)
        {
            if (s_file != null)
                (t_root, t_bodies, t_il) = (root, [], il);
        }

        /// <summary>Тело, которое генератор попросил, чтобы встроить в метод root. Встроено ли оно, видно потом по перемещениям.</summary>
        public static MethodIL Body(MethodDesc root, MethodIL il)
        {
            if (s_file != null && il != null)
                Bodies(root).Add(il);
            return il;
        }

        private static List<MethodIL> Bodies(MethodDesc root)
        {
            if (t_root != root)
                (t_root, t_bodies) = (root, []);
            return t_bodies;
        }

        public static void Write(MethodDesc method, ReadOnlySpan<byte> code, ReadOnlySpan<Reloc> relocs)
        {
            if (s_file == null)
                return;
            MethodIL il = t_il;
            List<MethodIL> bodies = Bodies(method);
            t_root = null;
            var targets = new List<string>();
            var called = new HashSet<MethodDesc>();
            foreach (ref readonly Reloc r in relocs)
            {
                if (r.Target is IMethodNode node)
                    called.Add(node.Method);
                targets.Add(r.Offset + ":" + Target((ISymbolNode)r.Target));
            }
            bodies.RemoveAll(b => called.Contains(b.OwningMethod.GetCanonMethodTarget(CanonicalFormKind.Specific)));

            var args = new List<string>();
            MethodSignature signature = method.Signature;
            if (!signature.IsStatic)
                args.Add(method.OwningType.IsValueType ? "M" : "R");
            // Скрытый аргумент общего кода дженериков сдвигает регистры остальных.
            if (method.RequiresInstArg())
                args.Add("G");
            for (int i = 0; i < signature.Length; i++)
                args.Add(Name(signature[i]));
            string flags = (il.IsInitLocals ? "1" : "0") + (il.GetExceptionRegions().Length != 0 ? "e" : "");
            string line = string.Join('|', string.Join(',', args), string.Join(',', il.GetLocals().Select(l => Name(l.Type))), flags,
                signature.ReturnType.IsVoid ? "-" : Name(signature.ReturnType), Convert.ToHexStringLower(il.GetILBytes()), Convert.ToHexStringLower(code),
                string.Join(',', targets), Clean(method.ToString()), string.Join(',', new Traits(called, bodies).Of(method, il, args)));
            lock (s_lock)
                s_file.WriteLine(line);
        }

        private static string Clean(string name) => string.Concat(name.Select(c => c is '|' or ',' or < ' ' or > '~' ? '_' : c));

        // Помощников, которые только бросают исключение, проверяющий знает. Имена остальных нужны обзору.
        private static string Target(ISymbolNode target)
        {
            string name = target switch { IMethodNode node => "method " + node.Method, ReadyToRunHelperNode helper => "helper " + helper.Id, _ => target.GetType().Name + " " + target };
            return name.EndsWith("ThrowHelpers.ThrowOverflowException()", StringComparison.Ordinal) ? "O"
                : name.EndsWith("ThrowHelpers.ThrowDivideByZeroException()", StringComparison.Ordinal) ? "D" : "?" + Clean(name);
        }

        private static string Name(TypeDesc type)
        {
            type = type.UnderlyingType;
            switch (type.Category)
            {
                case TypeFlags.Boolean or TypeFlags.Byte: return "U1";
                case TypeFlags.SByte: return "I1";
                case TypeFlags.Int16: return "I2";
                case TypeFlags.UInt16 or TypeFlags.Char: return "U2";
                case TypeFlags.Int32 or TypeFlags.UInt32: return "I4";
                case TypeFlags.Int64 or TypeFlags.UInt64: return "I8";
                case TypeFlags.Single: return "R4";
                case TypeFlags.Double: return "R8";
                case TypeFlags.IntPtr or TypeFlags.UIntPtr or TypeFlags.Pointer or TypeFlags.FunctionPointer: return "N";
                case TypeFlags.ByRef: return "M";
            }
            if (!type.IsValueType)
                return "R";
            return type.IsIntrinsic && type.ToString().Contains("Vector", StringComparison.Ordinal) ? "V" : "S";
        }

        /// <summary>Чем пользуется метод вместе со встроенными телами. Лишнее возможно: код под невыполнимым условием тоже считается.</summary>
        private sealed class Traits(HashSet<MethodDesc> called, List<MethodIL> bodies)
        {
            private readonly SortedSet<string> _found = new(StringComparer.Ordinal);

            public IEnumerable<string> Of(MethodDesc method, MethodIL il, List<string> args)
            {
                if (!method.Signature.IsStatic)
                    _found.Add("instance method");
                if (args.Contains("G"))
                    _found.Add("hidden generic argument");
                if (args.Count(a => a is not ("R4" or "R8" or "S" or "V")) > 6)
                    _found.Add("more than 6 arguments");
                Signature(method.Signature);
                Body(il);
                foreach (MethodIL body in bodies)
                {
                    _found.Add("inlined call");
                    Signature(body.OwningMethod.Signature);
                    Body(body);
                }
                return _found;
            }

            private void Signature(MethodSignature signature)
            {
                if (!signature.ReturnType.IsVoid)
                    Type(signature.ReturnType);
                for (int i = 0; i < signature.Length; i++)
                    Type(signature[i]);
            }

            private void Type(TypeDesc type)
            {
                string trait = Name(type) switch { "R" => "references", "M" => "byrefs", "N" => "native int", "R4" or "R8" => "floats", "S" => "structs", "V" => "vectors", _ => null };
                if (trait != null)
                    _found.Add(trait);
            }

            private void Body(MethodIL il)
            {
                if (il.GetExceptionRegions().Length != 0)
                    _found.Add("exception handlers");
                foreach (LocalVariableDefinition local in il.GetLocals())
                    Type(local.Type);
                var reader = new ILReader(il.GetILBytes());
                while (reader.HasNext)
                {
                    ILOpcode op = reader.ReadILOpcode();
                    if (op is ILOpcode.call or ILOpcode.callvirt or ILOpcode.newobj)
                        Call(op, (MethodDesc)il.GetObject(reader.ReadILToken()));
                    else if (op is ILOpcode.ldobj or ILOpcode.stobj or ILOpcode.ldelem or ILOpcode.stelem or ILOpcode.initobj)
                    {
                        Type((TypeDesc)il.GetObject(reader.ReadILToken()));
                        _found.Add(op is ILOpcode.ldelem or ILOpcode.stelem ? "arrays" : "indirect access");
                    }
                    else if (op is ILOpcode.ldfld or ILOpcode.stfld or ILOpcode.ldflda or ILOpcode.ldsfld or ILOpcode.stsfld or ILOpcode.ldsflda)
                    {
                        var field = (FieldDesc)il.GetObject(reader.ReadILToken());
                        _found.Add(field.IsStatic ? "static fields" : "fields");
                        Type(field.FieldType);
                    }
                    else
                    {
                        reader.Skip(op);
                        if (Trait(op) is { } trait)
                            _found.Add(trait);
                    }
                }
            }

            private static string Trait(ILOpcode op) => op switch
            {
                ILOpcode.ldarga or ILOpcode.ldarga_s or ILOpcode.ldloca or ILOpcode.ldloca_s => "address of a local",
                ILOpcode.ldnull => "references",
                ILOpcode.ldc_r4 or ILOpcode.ldc_r8 or ILOpcode.conv_r4 or ILOpcode.conv_r8 or ILOpcode.conv_r_un or ILOpcode.ckfinite => "floats",
                ILOpcode.ldind_r4 or ILOpcode.ldind_r8 or ILOpcode.ldelem_r4 or ILOpcode.ldelem_r8 or ILOpcode.stind_r4 or ILOpcode.stind_r8 or ILOpcode.stelem_r4 or ILOpcode.stelem_r8 => "floats",
                ILOpcode.conv_i or ILOpcode.conv_u or ILOpcode.conv_ovf_i or ILOpcode.conv_ovf_u or ILOpcode.conv_ovf_i_un or ILOpcode.conv_ovf_u_un => "native int",
                >= ILOpcode.ldind_i1 and <= ILOpcode.stind_i8 or ILOpcode.stind_i or ILOpcode.cpobj or ILOpcode.initblk or ILOpcode.cpblk => "indirect access",
                >= ILOpcode.ldlen and <= ILOpcode.stelem_i8 => "arrays",
                ILOpcode.stelem_ref => "array covariance",
                ILOpcode.newarr => "allocation",
                ILOpcode.box or ILOpcode.unbox or ILOpcode.unbox_any => "boxing",
                ILOpcode.castclass or ILOpcode.isinst => "casts",
                ILOpcode.ldstr => "string literals",
                ILOpcode.ldtoken or ILOpcode.sizeof_ => "type tokens",
                ILOpcode.ldftn or ILOpcode.ldvirtftn => "function pointers",
                ILOpcode.calli => "indirect call",
                ILOpcode.throw_ or ILOpcode.rethrow => "throw",
                ILOpcode.switch_ => "switch",
                ILOpcode.localloc => "stackalloc",
                _ => null,
            };

            private void Call(ILOpcode op, MethodDesc target)
            {
                Signature(target.Signature);
                TypeDesc owner = target.OwningType;
                if (op == ILOpcode.newobj && !owner.IsValueType)
                {
                    _found.Add(owner.IsDelegate ? "delegate creation" : "allocation");
                    if (owner.IsDelegate)
                        return;
                }
                if (owner.IsDelegate && target.GetName() == "Invoke")
                    _found.Add("delegate call");
                else if (called.Contains(target.GetCanonMethodTarget(CanonicalFormKind.Specific)) || op == ILOpcode.callvirt && called.Any(m => Same(m, target)))
                    _found.Add("direct call");
                else if (bodies.Exists(b => b.OwningMethod == target || op == ILOpcode.callvirt && Same(b.OwningMethod, target)))
                    return;
                else
                    _found.Add(op != ILOpcode.callvirt || !target.IsVirtual ? "intrinsic or removed call" : owner.IsInterface ? "interface call" : "virtual call");
            }

            // Виртуальный вызов, у которого генератор узнал цель: тело или адрес у переопределения.
            private static bool Same(MethodDesc found, MethodDesc wanted) => found.GetName() == wanted.GetName() && found.Signature.Length == wanted.Signature.Length;
        }
    }
}
