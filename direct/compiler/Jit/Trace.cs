// Запись пути одного метода через генератор в файл JSON: SFAH_DIRECT_TRACE. Её читают внешние проверки.
// Формат описан в direct/README.md; любая его перемена меняет Format.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using ILCompiler;
using ILCompiler.DependencyAnalysis;

using Internal.IL;
using Internal.JitInterface;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    /// <summary>Откуда взялась машинная инструкция.</summary>
    internal enum Origin : byte { Prolog, Param, Catch, Start, Before, Edge, Ins, After, Epilog, Pad, Throw }

    internal sealed class Trace : IWatcher
    {
        public const int Format = 1;

        private static readonly JsonWriterOptions s_options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true };
        private static readonly ConcurrentDictionary<string, string> s_written = new();

        private readonly CorInfoImpl _ee;
        private readonly Func _f;
        private readonly Flow _flow;
        private readonly MethodIL _il;
        private readonly List<(string Name, byte[] Body, int Same)> _stages = [];
        private readonly ArrayBufferWriter<byte> _allocBuffer = new(), _codeBuffer = new();
        private readonly Utf8JsonWriter _alloc, _code;

        public Trace(CorInfoImpl ee, Func f, Flow flow, MethodIL il)
        {
            (_ee, _f, _flow, _il) = (ee, f, flow, il);
            _alloc = new Utf8JsonWriter(_allocBuffer, s_options);
            _code = new Utf8JsonWriter(_codeBuffer, s_options);
        }

        /// <summary>Имена символов дает ILC: они одинаковы во всех запусках.</summary>
        public string Name(object symbol) => symbol is ISymbolNode node ? node.GetMangledName(_ee.DFactory.NameMangler) : throw new NotSupportedException("запись: символ " + symbol?.GetType().Name);

        // ---------- Промежуточное представление ----------

        public void Stage(string name, IReadOnlyList<Block> blocks)
        {
            var buffer = new ArrayBufferWriter<byte>(1 << 14);
            using (var w = new Utf8JsonWriter(buffer, s_options))
            {
                w.WriteStartObject();
                w.WriteStartArray("blocks");
                foreach (Block b in blocks)
                    WriteBlock(w, b);
                w.WriteEndArray();
                w.WriteStartArray("vars");
                for (int v = 0; v < _f.VarCount; v++)
                    WriteVar(w, v);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            byte[] body = buffer.WrittenSpan.ToArray();
            // Шаг, который ничего не изменил, записывается ссылкой: иначе файлы выросли бы в разы.
            int last = _stages.Count - 1;
            if (last >= 0 && _stages[last].Same >= 0)
                last = _stages[last].Same;
            bool same = last >= 0 && body.AsSpan().SequenceEqual(_stages[last].Body);
            _stages.Add((name, same ? null : body, same ? last : -1));
        }

        private void WriteBlock(Utf8JsonWriter w, Block b)
        {
            w.WriteStartObject();
            w.WriteNumber("id", b.Id);
            w.WriteStartArray("preds");
            foreach (int p in b.Preds)
                w.WriteNumberValue(p);
            w.WriteEndArray();
            w.WriteStartArray("succ");
            foreach (int s in b.Succ)
                w.WriteNumberValue(s);
            w.WriteEndArray();
            w.WriteNumber("try", b.Try);
            w.WriteNumber("handler", b.Handler);
            w.WriteNumber("funclet", b.Funclet);
            Flag(w, "entry", b.IsHandlerEntry);
            Flag(w, "filter", b.IsFilter);
            Flag(w, "reloads", b.ReloadsFrame);
            w.WriteStartArray("ins");
            for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                WriteIns(w, id, b);
            w.WriteEndArray();
            w.WriteEndObject();
        }

        private static void Flag(Utf8JsonWriter w, string name, bool value)
        {
            if (value)
                w.WriteBoolean(name, true);
        }

        private static void Nonzero(Utf8JsonWriter w, string name, long value)
        {
            if (value != 0)
                w.WriteNumber(name, value);
        }

        private void WriteIns(Utf8JsonWriter w, int id, Block b)
        {
            ref Ins i = ref _f.Ins[id];
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteString("op", i.Op.ToString());
            w.WriteString("ty", i.Ty.ToString());
            switch (i.Op)
            {
                case Op.Phi:
                {
                    Span<int> args = _f.Phi(id);
                    w.WriteStartArray("phi");
                    for (int k = 0; k < args.Length; k++)
                    {
                        w.WriteStartArray();
                        w.WriteNumberValue(b.Preds[k]);
                        w.WriteNumberValue(args[k]);
                        w.WriteEndArray();
                    }
                    w.WriteEndArray();
                    break;
                }
                case Op.Call:
                    WriteCall(w, i);
                    break;
                default:
                    for (int k = 0; k < 3; k++)
                    {
                        int v = Operands.At(ref i, k);
                        if (v != 0)
                            w.WriteNumber(k == 0 ? "a" : k == 1 ? "b" : "c", v);
                    }
                    break;
            }
            if (i.Op is Op.LclAddr or Op.LdVar or Op.StVar)
                w.WriteNumber("var", i.A);
            switch (i.Op)
            {
                case Op.Load: case Op.Store: case Op.StoreRef: case Op.LdVar: case Op.StVar: case Op.Xchg: case Op.Xadd: case Op.CmpXchg: case Op.LockAnd: case Op.LockOr: case Op.LockXor:
                    w.WriteString("mem", i.Mem.ToString());
                    break;
                case Op.Cmp:
                    w.WriteString("cond", i.Cond.ToString());
                    break;
                case Op.F2I: case Op.F2L: case Op.F2UI: case Op.F2UL:
                    w.WriteString("from", ((Ty)i.Sub).ToString());
                    break;
                case Op.Hw:
                    w.WriteString("form", Hw.Form(i).ToString());
                    // У этих видов код операции подразумевается.
                    if (Hw.Form(i) is not (HwForm.Cast or HwForm.Crc32 or HwForm.Divide))
                        w.WriteString("sse", Hw.Op(i).ToString());
                    if (Hw.Imm(i) >= 0)
                        w.WriteNumber("imm8", Hw.Imm(i));
                    Nonzero(w, "extra", Hw.Extra(i));
                    break;
                default:
                    // Остаток от прежнего вида инструкции (Phi, Mov) ничего не значит, но виден.
                    Nonzero(w, "sub", i.Sub);
                    break;
            }
            Nonzero(w, "scale", i.Scale);
            if (i.Op is not (Op.Hw or Op.Call) && (i.Imm != 0 || i.Op is Op.Const or Op.ConstF or Op.Param))
                w.WriteNumber("imm", i.Imm);
            switch (i.Sym)
            {
                case null: case CallInfo:
                    break;
                case VecConst v:
                {
                    Span<byte> bytes = stackalloc byte[16];
                    v.CopyTo(bytes);
                    w.WriteString("vec", Convert.ToHexStringLower(bytes));
                    break;
                }
                case TypeInfo type:
                    w.WriteStartObject("type");
                    WriteType(w, type);
                    w.WriteEndObject();
                    break;
                default:
                    w.WriteString("sym", Name(i.Sym));
                    break;
            }
            Flags(w, i.Flags);
            w.WriteEndObject();
        }

        private static void Flags(Utf8JsonWriter w, InsFlags flags)
        {
            if (flags == 0)
                return;
            w.WriteStartArray("flags");
            for (uint m = (uint)flags; m != 0; m &= m - 1)
                w.WriteStringValue(((InsFlags)(m & (~m + 1))).ToString());
            w.WriteEndArray();
        }

        private static void WriteType(Utf8JsonWriter w, TypeInfo type)
        {
            w.WriteString("name", type.Type?.ToString());
            w.WriteNumber("size", type.Size);
            Numbers(w, "refs", type.GcRefs);
            Numbers(w, "byrefs", type.GcByRefs);
        }

        private static void Numbers(Utf8JsonWriter w, string name, IReadOnlyCollection<int> values)
        {
            if (values.Count == 0)
                return;
            w.WriteStartArray(name);
            foreach (int v in values)
                w.WriteNumberValue(v);
            w.WriteEndArray();
        }

        private void WriteCall(Utf8JsonWriter w, in Ins i)
        {
            var call = (CallInfo)i.Sym;
            w.WriteStartObject("call");
            w.WriteString("kind", call.Kind.ToString());
            if (call.Target != null)
                w.WriteString("sym", Name(call.Target));
            if (call.Method != null)
                w.WriteString("method", call.Method.ToString());
            if (call.Helper != 0)
                w.WriteString("helper", call.Helper.ToString());
            Nonzero(w, "cell", call.CellVal);
            Nonzero(w, "target", call.TargetVal);
            Nonzero(w, "disp", call.TargetDisp);
            w.WriteStartArray("args");
            for (int k = 0; k < call.ArgCount; k++)
            {
                ref CallArg arg = ref call.Args[k];
                w.WriteStartObject();
                w.WriteNumber("value", arg.Val);
                w.WriteString("ty", arg.Ty.ToString());
                w.WriteString("place", arg.Place.ToString());
                // Регистры — в общей нумерации мест, стек — смещение от rsp.
                w.WriteNumber("to", arg.Place switch { ArgPlace.Gpr => Abi.Gpr[arg.Loc], ArgPlace.Xmm => 16 + arg.Loc, _ => arg.Loc });
                if (arg.Mem != Mem.None)
                    w.WriteString("mem", arg.Mem.ToString());
                Nonzero(w, "size", arg.Size);
                if (arg.Type != null && arg.Place == ArgPlace.StackCopy)
                {
                    w.WriteStartObject("type");
                    WriteType(w, arg.Type);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            Nonzero(w, "stack", call.StackSize);
            if (i.Ty != Ty.Void)
                w.WriteNumber("ret", i.Ty.IsXmm() ? 16 : (int)Reg.RAX);
            if (call.RetHi != Ty.Void)
            {
                w.WriteString("tyHi", call.RetHi.ToString());
                w.WriteNumber("retHi", Emitter.HighReg(call));
            }
            Flag(w, "noReturn", call.NoReturn);
            Flag(w, "noGc", call.NoGc);
            Flag(w, "pure", call.Pure);
            Flag(w, "init", call.Init);
            Flag(w, "noSideEffects", call.NoSideEffects);
            Flag(w, "newArray", call.NewArray);
            Flag(w, "jump", call.Jump);
            Flag(w, "killAll", call.KillAll || call.PInvokeBegin);
            Flag(w, "unmanaged", call.Unmanaged);
            if (call.Small != Mem.None)
                w.WriteString("small", call.Small.ToString());
            w.WriteEndObject();
        }

        private void WriteVar(Utf8JsonWriter w, int id)
        {
            ref Var v = ref _f.Vars[id];
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteString("ty", v.Ty.ToString());
            w.WriteString("mem", v.Mem.ToString());
            if (v.Type != null)
            {
                w.WriteStartObject("type");
                WriteType(w, v.Type);
                w.WriteEndObject();
            }
            Flag(w, "inMemory", v.InMemory);
            Flag(w, "pinned", v.Pinned);
            Flag(w, "writeThrough", v.WriteThrough);
            Flag(w, "param", v.IsParam);
            Flag(w, "mustZero", v.MustZero);
            Flag(w, "incoming", v.Incoming);
            if (v.Incoming)
                w.WriteNumber("frame", v.Frame);
            if (v.Parent >= 0)
            {
                w.WriteNumber("parent", v.Parent);
                w.WriteNumber("offset", v.ParentOffset);
            }
            w.WriteEndObject();
        }

        // ---------- Распределение регистров ----------

        /// <summary>Вызывается до выпуска кода: выпуск забирает перестановки из распределителя.</summary>
        public void Allocation(RegAlloc ra)
        {
            Utf8JsonWriter w = _alloc;
            w.WriteStartObject();
            w.WriteStartArray("blocks");
            foreach (Block b in ra.Order)
            {
                w.WriteStartObject();
                w.WriteNumber("id", b.Id);
                w.WriteNumber("from", b.From);
                w.WriteNumber("to", b.To);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("ins");
            foreach (Block b in ra.Order)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                    Allocated(w, ra, id, b);
            }
            w.WriteEndArray();
            w.WriteStartArray("moves");
            foreach (Block b in ra.Order)
            {
                Moves(w, ra, "start", "block", b.Id, ra.Start[b.Order]);
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    Moves(w, ra, "before", "ins", id, ra.Before[ra.Index[id]]);
                    Moves(w, ra, "edge", "ins", id, ra.Edge[ra.Index[id]]);
                    Moves(w, ra, "after", "ins", id, ra.After[ra.Index[id]]);
                }
            }
            w.WriteEndArray();
            w.WriteStartArray("storeAtDef");
            for (int k = 1; k < ra.IntervalCount; k++)
            {
                if (ra.Intervals[k].Parent != k || !ra.StoreAtDef[k])
                    continue;
                w.WriteStartObject();
                w.WriteNumber("value", ra.Intervals[k].Value);
                w.WriteNumber("slot", ra.HomeSlot(k));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            Registers(w, "callee", ra.UsedCallee);
        }

        private void Allocated(Utf8JsonWriter w, RegAlloc ra, int id, Block b)
        {
            ref Ins i = ref _f.Ins[id];
            int pos = ra.Index[id] * 4;
            w.WriteStartObject();
            w.WriteNumber("id", id);
            w.WriteNumber("pos", pos);
            if (i.Has(InsFlags.Folded))
            {
                w.WriteEndObject();
                return;
            }
            if (i.Op != Op.Phi)
            {
                var list = new UseList(_f, new (int, byte)[UseList.Capacity(i)]);
                list.Collect(id);
                if (list.Count != 0)
                {
                    w.WriteStartArray("uses");
                    foreach ((int v, byte rule) in list.Items)
                    {
                        w.WriteStartObject();
                        w.WriteNumber("value", v);
                        w.WriteNumber("loc", ra.At(v, pos));
                        Flag(w, "reg", (rule & UseList.Reg) != 0);
                        Flag(w, "late", (rule & UseList.Late) != 0);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                uint kill = ra.Clobbers(ref i);
                if (kill != 0)
                    Registers(w, "kill", kill);
            }
            if (i.Ty != Ty.Void && ra.Of[id] != 0)
            {
                int at = i.Op is Op.Phi or Op.Param or Op.CatchArg ? b.From : i.Op == Op.RetHi ? ra.Index[i.A] * 4 + 2 : pos + 2, loc = ra.At(id, at);
                if (loc != RegAlloc.None)
                {
                    w.WriteNumber("def", loc);
                    w.WriteNumber("defPos", at);
                    if (i.Op == Op.Param)
                        w.WriteNumber("abi", i.Imm >= 100 ? 16 + (int)(i.Imm - 100) : Abi.Gpr[i.Imm]);
                    else if (i.Op == Op.CatchArg)
                        w.WriteNumber("abi", (int)Reg.RDI);
                }
            }
            w.WriteEndObject();
        }

        private static void Registers(Utf8JsonWriter w, string name, uint mask)
        {
            w.WriteStartArray(name);
            for (; mask != 0; mask &= mask - 1)
                w.WriteNumberValue(BitOperations.TrailingZeroCount(mask));
            w.WriteEndArray();
        }

        private static void Moves(Utf8JsonWriter w, RegAlloc ra, string when, string key, int at, int first)
        {
            if (first == 0)
                return;
            w.WriteStartObject();
            w.WriteString("when", when);
            w.WriteNumber(key, at);
            w.WriteStartArray("list");
            for (int m = first; m != 0; m = ra.Moves[m].Next)
            {
                Move move = ra.Moves[m];
                w.WriteStartObject();
                w.WriteNumber("value", move.Value);
                w.WriteNumber(move.Leaf != 0 ? "leaf" : "from", move.Leaf != 0 ? move.Leaf : move.From);
                w.WriteNumber("to", move.To);
                w.WriteString("ty", move.Ty.ToString());
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        // ---------- Происхождение кода ----------

        private struct Span
        {
            public int Pos, Ins;
            public Origin Origin;
            public bool Step;
            public Move Move;
        }

        private readonly List<Span> _spans = [];
        private readonly List<(int At, int Size)> _constants = [];

        /// <summary>Всё, что будет выпущено с этого места, пришло отсюда.</summary>
        public void From(int pos, Origin origin, int ins = 0) => _spans.Add(new Span { Pos = pos, Origin = origin, Ins = ins });

        /// <summary>Возврат к тому, что было до пролога, эпилога или перестановки внутри инструкции.</summary>
        public (Origin, int) Current => _spans.Count == 0 ? default : (_spans[^1].Origin, _spans[^1].Ins);

        /// <summary>Один шаг перестановки: внутри происхождения, которое идёт сейчас.</summary>
        public void Step(int pos, in Step step)
        {
            Span span = _spans[^1];
            (span.Pos, span.Step, span.Move) = (pos, true, step.Move);
            _spans.Add(span);
        }

        public void StepEnd(int pos)
        {
            (Origin origin, int ins) = Current;
            From(pos, origin, ins);
        }

        public void Constant(int at, int size) => _constants.Add((at, size));

        /// <summary>Инструкции кода. starts — их начала до сокращения переходов, final переводит их в окончательные.</summary>
        public void Code(byte[] code, List<int> starts, System.Func<int, int> final, ReadOnlySpan<Reloc> relocs)
        {
            Utf8JsonWriter w = _code;
            w.WriteStartObject("code");
            w.WriteString("bytes", Convert.ToHexStringLower(code));
            w.WriteStartArray("ins");
            int span = 0;
            for (int k = 0; k < starts.Count; k++)
            {
                int at = final(starts[k]), end = k + 1 < starts.Count ? final(starts[k + 1]) : code.Length;
                // Выравнивание, которому нечего добавить.
                if (end == at)
                    continue;
                // lock выпускается отдельно, но это приставка следующей инструкции.
                if (code[at] == 0xF0 && end == at + 1)
                {
                    end = k + 2 < starts.Count ? final(starts[k + 2]) : code.Length;
                    k++;
                }
                while (span + 1 < _spans.Count && _spans[span + 1].Pos <= starts[k])
                    span++;
                // Выравнивание длиннее 9 байт — несколько пустых инструкций, первые по 9.
                for (; end - at > 9 && code.AsSpan(at).StartsWith((ReadOnlySpan<byte>)[0x66, 0x0F, 0x1F, 0x84]); at += 9)
                    WriteCode(w, at, 9, _spans[span]);
                WriteCode(w, at, end - at, _spans[span]);
            }
            w.WriteEndArray();
            w.WriteStartArray("relocs");
            foreach (ref readonly Reloc r in relocs)
            {
                var target = (ISymbolNode)r.Target;
                w.WriteStartObject();
                w.WriteNumber("at", r.Offset);
                w.WriteString("kind", r.Kind.ToString());
                w.WriteString("sym", Name(target));
                Nonzero(w, "symOffset", target.Offset);
                Flag(w, "cell", target.RepresentsIndirectionCell);
                w.WriteNumber("addend", r.Kind == RelocKind.Dir64 ? BitConverter.ToInt64(code, r.Offset) : BitConverter.ToInt32(code, r.Offset));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }

        private static void WriteCode(Utf8JsonWriter w, int at, int size, in Span from)
        {
            w.WriteStartObject();
            w.WriteNumber("at", at);
            w.WriteNumber("size", size);
            w.WriteString("from", from.Origin switch
            {
                Origin.Prolog => "prolog", Origin.Param => "param", Origin.Catch => "catch", Origin.Start => "start", Origin.Before => "before", Origin.Edge => "edge",
                Origin.Ins => "ins", Origin.After => "after", Origin.Epilog => "epilog", Origin.Pad => "pad", _ => "throw",
            });
            Nonzero(w, "ir", from.Ins);
            if (from.Step)
            {
                w.WriteStartObject("step");
                w.WriteNumber(from.Move.Leaf != 0 ? "leaf" : "from", from.Move.Leaf != 0 ? from.Move.Leaf : from.Move.From);
                w.WriteNumber("to", from.Move.To);
                w.WriteString("ty", from.Move.Ty.ToString());
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }

        public void Blocks(IEnumerable<(int Id, int At)> blocks)
        {
            _code.WriteStartArray("blocks");
            foreach ((int id, int at) in blocks)
            {
                _code.WriteStartObject();
                _code.WriteNumber("id", id);
                _code.WriteNumber("at", at);
                _code.WriteEndObject();
            }
            _code.WriteEndArray();
        }

        public void Data(ISymbolNode node, ReadOnlySpan<byte> data, int align, IEnumerable<(int At, int[] Targets)> tables)
        {
            Utf8JsonWriter w = _code;
            if (node != null)
            {
                w.WriteStartObject("data");
                w.WriteString("sym", Name(node));
                w.WriteNumber("align", align);
                w.WriteString("bytes", Convert.ToHexStringLower(data));
                w.WriteStartArray("constants");
                foreach ((int at, int size) in _constants)
                {
                    w.WriteStartObject();
                    w.WriteNumber("at", at);
                    w.WriteNumber("size", size);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartArray("tables");
                foreach ((int at, int[] targets) in tables)
                {
                    w.WriteStartObject();
                    w.WriteNumber("at", at);
                    w.WriteStartArray("targets");
                    foreach (int target in targets)
                        w.WriteNumberValue(target);
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }

        // ---------- Кадр, сборщик мусора, раскрутка, исключения ----------

        public void Frame(bool frame, bool dynamic, IReadOnlyList<Reg> saved, int size, int outgoing, int funclet, int zeroFrom, int zeroTo, IReadOnlyList<int> gcVars, IReadOnlyList<(int Words, int Offset)> slots)
        {
            Utf8JsonWriter w = _code;
            w.WriteStartObject("frame");
            w.WriteBoolean("rbp", frame);
            Flag(w, "dynamic", dynamic);
            w.WriteStartArray("saved");
            foreach (Reg r in saved)
                w.WriteNumberValue((int)r);
            w.WriteEndArray();
            w.WriteNumber("size", size);
            w.WriteNumber("outgoing", outgoing);
            w.WriteNumber("funcletSize", funclet);
            w.WriteNumber("incoming", _f.IncomingStack);
            if (zeroFrom != zeroTo)
            {
                w.WriteNumber("zeroFrom", zeroFrom);
                w.WriteNumber("zeroTo", zeroTo);
            }
            w.WriteStartArray("vars");
            for (int v = 0; v < _f.VarCount; v++)
            {
                if (!_f.Vars[v].HasFrame)
                    continue;
                w.WriteStartObject();
                w.WriteNumber("id", v);
                w.WriteNumber("offset", _f.Vars[v].Frame);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            Numbers(w, "gcVars", gcVars);
            w.WriteEndObject();
            _alloc.WriteStartArray("slots");
            for (int k = 0; k < slots.Count; k++)
            {
                _alloc.WriteStartObject();
                _alloc.WriteNumber("loc", RegAlloc.FirstSlot + k);
                _alloc.WriteNumber("words", slots[k].Words);
                _alloc.WriteNumber("offset", slots[k].Offset);
                _alloc.WriteEndObject();
            }
            _alloc.WriteEndArray();
        }

        /// <summary>То, что получил кодировщик, а не то, из чего это посчитано. Вызывается до его Finish.</summary>
        public void Gc(GcInfoEncoder gc)
        {
            _code.WriteStartObject("gc");
            gc.Describe(_code);
        }

        public void GcEnd(byte[] bytes)
        {
            _code.WriteString("bytes", Convert.ToHexStringLower(bytes));
            _code.WriteEndObject();
        }

        public void Unwind(FrameInfo[] frames, IReadOnlyList<int> funclets)
        {
            Utf8JsonWriter w = _code;
            w.WriteStartArray("unwind");
            for (int k = 0; k < frames.Length; k++)
            {
                FrameInfo f = frames[k];
                w.WriteStartObject();
                w.WriteNumber("funclet", funclets[k]);
                w.WriteString("kind", (f.Flags & FrameInfoFlags.Filter) != 0 ? "filter" : (f.Flags & FrameInfoFlags.Handler) != 0 ? "handler" : (f.Flags & FrameInfoFlags.ReversePInvoke) != 0 ? "reversePInvoke" : "method");
                w.WriteNumber("from", f.StartOffset);
                w.WriteNumber("to", f.EndOffset);
                w.WriteStartArray("ops");
                for (int at = 0; at < f.BlobData.Length; at += 8)
                {
                    // Запись CFI_CODE: смещение, вид, регистр DWARF, число.
                    w.WriteStartObject();
                    w.WriteNumber("after", f.BlobData[at]);
                    int kind = f.BlobData[at + 1], reg = BitConverter.ToInt16(f.BlobData, at + 2), value = BitConverter.ToInt32(f.BlobData, at + 4);
                    w.WriteString("op", kind switch { 0 => "adjustCfa", 1 => "cfaRegister", 2 => "saved", _ => throw new InvalidOperationException("запись: раскрутка " + kind) });
                    if (kind == 0)
                        w.WriteNumber("value", value);
                    else
                        w.WriteNumber("reg", UnwindEncoder.FromDwarf(reg));
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }

        public void Clauses(CORINFO_EH_CLAUSE[] clauses)
        {
            Utf8JsonWriter w = _code;
            w.WriteStartArray("eh");
            foreach (CORINFO_EH_CLAUSE c in clauses ?? [])
            {
                const CORINFO_EH_CLAUSE_FLAGS special = CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FILTER | CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FINALLY | CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FAULT;
                CORINFO_EH_CLAUSE_FLAGS kind = c.Flags & special;
                w.WriteStartObject();
                w.WriteString("kind", kind switch
                {
                    0 => "Catch", CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FILTER => "Filter", CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FINALLY => "Finally", _ => "Fault",
                });
                Flag(w, "sameTry", (c.Flags & CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_SAMETRY) != 0);
                // В полях длины конец участка: так их читает ILC.
                w.WriteNumber("tryFrom", c.TryOffset);
                w.WriteNumber("tryTo", c.TryLength);
                w.WriteNumber("handlerFrom", c.HandlerOffset);
                w.WriteNumber("handlerTo", c.HandlerLength);
                if (kind == CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FILTER)
                    w.WriteNumber("filterFrom", c.ClassTokenOrOffset);
                else if (kind == 0)
                    w.WriteString("type", _il.GetObject((int)c.ClassTokenOrOffset).ToString());
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }

        private void Regions(Utf8JsonWriter w)
        {
            w.WriteStartArray("regions");
            for (int k = 0; k < _f.Eh.Count; k++)
            {
                EhClause eh = _f.Eh[k];
                w.WriteStartObject();
                w.WriteNumber("id", k);
                w.WriteString("kind", eh.Kind.ToString());
                w.WriteNumber("handlerBlock", eh.HandlerBlock);
                w.WriteNumber("funclet", eh.Funclet);
                if (eh.Kind == EhKind.Filter)
                {
                    w.WriteNumber("filterBlock", eh.FilterBlock);
                    w.WriteNumber("filterFunclet", eh.FilterFunclet);
                }
                w.WriteNumber("enclosingTry", eh.EnclosingTry);
                w.WriteNumber("enclosingHandler", eh.EnclosingHandler);
                Flag(w, "inFilter", eh.InFilter);
                if (eh.SameTryAs >= 0)
                    w.WriteNumber("sameTryAs", eh.SameTryAs);
                if (eh.Kind == EhKind.Catch)
                    w.WriteString("type", eh.IL.GetObject(eh.ClassToken).ToString());
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }

        // ---------- Файл ----------

        public void Save(string folder)
        {
            string method = _ee.DMethod.ToString(), symbol = Name(_ee.DMethodSymbol);
            _alloc.WriteEndObject();
            _alloc.Flush();
            _code.Flush();
            // Записи огромного метода — сотни мегабайт: файл складывается из готовых кусков, без общей копии в памяти.
            var parts = new List<ReadOnlyMemory<byte>>();
            void Text(string text) => parts.Add(Encoding.UTF8.GetBytes(text));
            var head = new ArrayBufferWriter<byte>(1 << 12);
            using (var w = new Utf8JsonWriter(head, s_options))
            {
                w.WriteStartObject();
                w.WriteNumber("format", Format);
                w.WriteString("method", method);
                w.WriteString("symbol", symbol);
                Regions(w);
                w.Flush();
            }
            parts.Add(head.WrittenMemory);
            Text(",\"stages\":[");
            for (int k = 0; k < _stages.Count; k++)
            {
                (string name, byte[] body, int same) = _stages[k];
                Text($"{(k > 0 ? "," : "")}{{\"name\":\"{name}\",");
                if (body == null)
                    Text($"\"same\":\"{_stages[same].Name}\"}}");
                else
                {
                    Text("\"ir\":");
                    parts.Add(body);
                    Text("}");
                }
            }
            Text("],\"allocation\":");
            parts.Add(_allocBuffer.WrittenMemory);
            // Разделы кода пишутся подряд без внешних скобок.
            Text(",");
            parts.Add(_codeBuffer.WrittenMemory);
            Text("}\n");

            // Имя символа у методов разное, имя метода может повторяться. Длинные имена и чужие знаки в имя файла не идут.
            var name0 = new StringBuilder();
            foreach (char c in method.TrimStart('['))
            {
                if (name0.Length == 80)
                    break;
                name0.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' ? c : '-');
            }
            string file = $"{name0}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(symbol)).AsSpan(0, 8))}.json";
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (ReadOnlyMemory<byte> part in parts)
                hash.AppendData(part.Span);
            string content = Convert.ToHexStringLower(hash.GetHashAndReset());
            string known = s_written.GetOrAdd(file, content);
            if (known != content)
                throw new IOException($"запись: у символа {symbol} два разных тела");
            Directory.CreateDirectory(folder);
            using FileStream output = File.Create(Path.Combine(folder, file));
            foreach (ReadOnlyMemory<byte> part in parts)
                output.Write(part.Span);
        }
    }
}
