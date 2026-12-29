// Выпуск машинного кода: кадр, инструкции, перестановки, таблицы исключений, сведения для сборщика мусора.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;

using ILCompiler.DependencyAnalysis;

using Internal.JitInterface;

namespace Sfah.Direct
{
    internal sealed partial class Emitter(CorInfoImpl ee, Func f, Flow flow, RegAlloc ra)
    {
        public const int InlineZero = 128, InlineCopy = 128, BulkBarrier = 96;
        private const Reg Scratch = (Reg)Shuffler.Scratch;
        private const Xmm ScratchX = (Xmm)(Shuffler.ScratchX - 16);

        private readonly CorInfoImpl _ee = ee;
        private readonly Func _f = f;
        private readonly Flow _flow = flow;
        private readonly RegAlloc _ra = ra;
        private readonly Assembler _a = new();
        private readonly UnwindEncoder _unwind = new();
        private readonly GcInfoEncoder _gc = new();

        // Кадр
        private bool _frame, _full;
        private int _saved, _outgoing, _frameSize, _slotBase, _funcletSize;
        private uint _callee;
        private readonly List<int> _gcVars = [];
        private int _zeroFrom, _zeroTo;

        // Метки кода
        private Label[] _blocks = [];
        private Label _start;
        private bool _falls;
        private int _pos;
        private Block _block;

        private struct Mark
        {
            /// <summary>Начало до перестановок, начало самой инструкции, адрес возврата вызова, конец.</summary>
            public Label S, B, R, E;
            public bool Call, NoSafePoint, First, Single, Edge;
            public byte Result;
        }

        private Mark[] _marks = [];
        // Адреса возврата вызовов, на которых async-метод приостанавливается: по ним трассировка стека находит метод.
        private Label[] _resume = [];
        private bool[] _resumed = [];

        private struct Region
        {
            public int Funclet, Try;
            public Label From, To;
        }

        private readonly List<Region> _pieces = [];
        private readonly List<(int Funclet, Label Start, Label End, byte[] Unwind, bool Filter)> _bodies = [];
        private readonly List<(int Funclet, int Try, CorInfoHelpFunc Helper, Label Label)> _throws = [];
        private readonly List<Label> _throwReturns = [];
        private readonly List<(int From, int To, Label A, Label B)> _hidden = [];

        // Константы метода
        private byte[] _data = new byte[256];
        private int _dataSize, _dataAlign;
        private readonly List<(int At, Label[] Targets)> _tables = [];
        private ISymbolNode _dataNode;

        public static int HighReg(CallInfo call) => call.RetHiInXmm ? call.RetInXmm ? 17 : 16 : call.RetInXmm ? (int)Reg.RAX : (int)Reg.RDX;
        public static int HighReg(Func f) => f.Ret1.IsXmm() ? f.Ret0.IsXmm() ? 17 : 16 : f.Ret0.IsXmm() ? (int)Reg.RAX : (int)Reg.RDX;

        // ---------- Метод ----------

        private Trace _trace;
        private IWatcher _watcher;

        public void Run(Trace trace, IWatcher watcher)
        {
            (_trace, _watcher) = (trace, watcher);
            _a.Reset();
            if (_a.Starts != null || trace != null)
                _a.Starts = trace == null ? null : [];
            _a.UseVex = false;
            _pieces.Clear();
            _bodies.Clear();
            _throws.Clear();
            _throwReturns.Clear();
            _hidden.Clear();
            _tables.Clear();
            _lines.Clear();
            _dataSize = 0;
            _dataAlign = 8;
            _dataNode = null;
            _lastReturn = -1;
            _resume = new Label[_f.AsyncStates];
            _resumed = new bool[_f.AsyncStates];
            int n = _ra.InsTotal;
            if (_marks.Length < n + 1)
                _marks = new Mark[n * 2 + 16];
            Array.Clear(_marks, 0, n + 1);
            if (_blocks.Length < _f.Blocks.Count)
            {
                _blocks = new Label[_f.Blocks.Count * 2];
                _trivial = new bool[_f.Blocks.Count * 2];
            }
            _full = _f.Eh.Count != 0 && HasLiveEh() || HasTightLoop();
            LayoutFrame();
            foreach (Block b in _ra.Order)
            {
                _blocks[b.Id] = _a.NewLabel();
                _trivial[b.Id] = IsTrivial(b);
            }
            _start = _a.Mark();
            Body();
            _a.Finish();
            Publish();
        }

        private bool HasLiveEh()
        {
            foreach (Block b in _ra.Order)
            {
                if (b.Funclet != 0 || b.Try >= 0)
                    return true;
            }
            return false;
        }

        // Цикл, который можно пройти, не встретив вызова: сборщик должен уметь остановить его где угодно.
        private bool HasTightLoop()
        {
            foreach (Block head in _ra.Order)
            {
                if (!head.IsLoopHead)
                    continue;
                foreach (int p in head.Preds)
                {
                    Block latch = _f.Blocks[p];
                    if (!_flow.Dominates(head, latch))
                        continue;
                    bool safe = false;
                    for (Block b = latch; !safe; b = _f.Blocks[b.IDom])
                    {
                        for (int id = b.First; id != 0 && !safe; id = _f.Ins[id].Next)
                            safe = _f.Ins[id].Op == Op.Call && !((CallInfo)_f.Ins[id].Sym).NoGc;
                        if (b == head)
                            break;
                    }
                    if (!safe)
                        return true;
                }
            }
            // Нисводимый граф: заголовка с доминированием нет, а цикл есть.
            foreach (Block b in _ra.Order)
            {
                foreach (int s in _flow.Normal(b) ? b.Succ : [])
                {
                    if (_f.Blocks[s].Rpo <= b.Rpo && !_f.Blocks[s].IsLoopHead)
                        return true;
                }
            }
            return false;
        }

        // ---------- Кадр ----------

        private void LayoutFrame()
        {
            _outgoing = 0;
            _gcVars.Clear();
            bool calls = false, frame = _f.HasLocAlloc || _f.Eh.Count != 0 || _f.HasPInvoke || _f.ReverseFrame >= 0;
            for (int v = 0; v < _f.VarCount; v++)
            {
                _f.Vars[v].Used = false;
                if (!_f.Vars[v].Incoming)
                    _f.Vars[v].HasFrame = false;
            }
            foreach (Block b in _ra.Order)
            {
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    ref Ins i = ref _f.Ins[id];
                    if (i.Op == Op.LclAddr)
                    {
                        _f.Vars[i.A].Used = true;
                        frame = true;
                    }
                    else if (i.Op == Op.Call)
                    {
                        calls |= !((CallInfo)i.Sym).Jump || ((CallInfo)i.Sym).StackSize != 0;
                        _outgoing = Math.Max(_outgoing, ((CallInfo)i.Sym).StackSize);
                    }
                    else if (i.Op is Op.TlsAddr or Op.GcPoll or Op.StoreRef or Op.CopyBlk or Op.BoundsCheck or Op.CheckOvf or Op.AddOvf or Op.SubOvf or Op.MulOvf or Op.AddOvfU or Op.SubOvfU or Op.MulOvfU)
                    {
                        calls = true;
                    }
                }
            }
            _callee = _f.HasPInvoke ? RegAlloc.CalleeGpr : _ra.UsedCallee;
            _frame = frame || calls || _callee != 0 || _ra.SlotWords != 0;
            _saved = BitOperations.PopCount(_callee);
            _outgoing = _outgoing + 15 & ~15;
            int size = _saved * 8 + _ra.SlotWords * 8;
            _slotBase = -size;
            // Переменные со ссылками лежат подряд: их обнуляет пролог.
            _zeroTo = -size;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int v = 0; v < _f.VarCount; v++)
                {
                    ref Var var = ref _f.Vars[v];
                    if (!var.Used)
                        continue;
                    bool gc = HasGc(var);
                    if (var.Incoming)
                    {
                        if (pass == 0 && gc)
                            _gcVars.Add(v);
                        continue;
                    }
                    if (gc != (pass == 0))
                        continue;
                    size += Math.Max(8, (var.Type?.Size ?? var.Mem.Size()) + 7 & ~7);
                    var.Frame = -size;
                    var.HasFrame = true;
                    if (gc)
                        _gcVars.Add(v);
                }
                if (pass == 0)
                    _zeroFrom = -size;
            }
            _frameSize = size - _saved * 8 + _outgoing;
            // До кадра в стеке лежат адрес возврата и rbp.
            if ((_saved * 8 + _frameSize) % 16 != 0)
                _frameSize += 8;
            _funcletSize = 8 + _outgoing;
        }

        private static bool HasGc(in Var v) => v.Ty is Ty.Ref or Ty.ByRef || (v.Ty == Ty.Struct && v.Type.HasGc);

        private int UnwindOffset(Label start) => _a.Position - _positions[start.Id];
        private readonly Dictionary<int, int> _positions = [];

        private void Prolog()
        {
            _unwind.Reset();
            int start = _a.Position;
            _watcher?.From(start, Origin.Prolog);
            if (_frame)
            {
                _a.Push(Reg.RBP);
                _unwind.Push(_a.Position - start, Reg.RBP);
                if (!_f.HasLocAlloc)
                    _a.Mov(8, Reg.RBP, Reg.RSP);
                foreach (Reg r in (ReadOnlySpan<Reg>)[Reg.R15, Reg.R14, Reg.R13, Reg.R12, Reg.RBX])
                {
                    if ((_callee >> (int)r & 1) == 0)
                        continue;
                    _a.Push(r);
                    _unwind.Push(_a.Position - start, r);
                }
                Allocate(_frameSize, start);
                if (_f.HasLocAlloc)
                {
                    int up = _frameSize + _saved * 8;
                    _a.Lea(8, Reg.RBP, new Addr(Reg.RSP, up));
                    _unwind.SetFrame(_a.Position - start, Reg.RBP, up);
                }
                ZeroFrame();
            }
            Params();
            _prologMark = _a.Mark();
        }

        private void Allocate(int size, int start)
        {
            if (size == 0)
                return;
            if (size >= 0x1000)
            {
                _a.Lea(8, Reg.R11, new Addr(Reg.RSP, -size));
                _a.Call(_ee.DFactory.ExternFunctionSymbol(new Internal.Text.Utf8String("RhpStackProbe"u8)));
                _a.Mov(8, Reg.RSP, Reg.R11);
            }
            else
            {
                _a.Alu(AluOp.Sub, 8, Reg.RSP, size);
            }
            _unwind.Alloc(_a.Position - start, size);
        }

        private void ZeroFrame()
        {
            int size = _zeroTo - _zeroFrom;
            if (size == 0)
                return;
            if (size == 8)
            {
                _a.Mov(8, new Addr(Reg.RBP, _zeroFrom), 0);
                return;
            }
            _a.Vec(SseOp.Xorps, 16, ScratchX, ScratchX, ScratchX);
            if (size <= 256)
            {
                ZeroAt(new Addr(Reg.RBP, _zeroFrom), size);
                return;
            }
            // Регистры аргументов заняты, свободен rax.
            int whole = size & ~15;
            if (whole != size)
                _a.Vec(SseOp.MovqMr, 16, ScratchX, new Addr(Reg.RBP, _zeroTo - 8));
            _a.MovImm(Reg.RAX, -whole);
            Label loop = _a.Mark();
            _a.Vec(SseOp.MovupsMr, 16, ScratchX, new Addr(Reg.RBP, Reg.RAX, 1, _zeroFrom + whole));
            _a.Alu(AluOp.Add, 8, Reg.RAX, 16);
            _a.Jcc(Cc.NE, loop);
        }

        // Аргументы приходят в регистрах соглашения, распределитель выбрал им свои.
        private void Params()
        {
            _watcher?.From(_a.Position, Origin.Param);
            _pending.Clear();
            for (int id = _f.Blocks[0].First; id != 0; id = _f.Ins[id].Next)
            {
                ref Ins i = ref _f.Ins[id];
                if (i.Op != Op.Param)
                    continue;
                int from = i.Imm >= 100 ? 16 + (int)(i.Imm - 100) : Abi.Gpr[i.Imm];
                int to = _ra.At(id, 0);
                if (from != to && to != RegAlloc.None)
                    _pending.Add(new Move { From = from, To = to, Ty = i.Ty });
            }
            Shuffle();
            _watcher?.From(_a.Position, Origin.After, FirstIns(0));
            // Аргументы — всегда первые инструкции. Если их нет, под номером 0 стоит обычная инструкция, и её перестановки идут после неё.
            if (_f.Ins[_f.Blocks[0].First].Op == Op.Param)
                Moves(_ra.After, 0, true);
        }

        // Инструкция, которой распределитель дал первый номер в блоке.
        private int FirstIns(int block) => _f.Blocks[block].First;

        private void Epilog(bool funclet, bool ret = true)
        {
            _watcher?.From(_a.Position, Origin.Epilog, _trace?.Current.Item2 ?? 0);
            if (funclet)
            {
                _a.Alu(AluOp.Add, 8, Reg.RSP, _funcletSize);
            }
            else if (_frame)
            {
                if (_f.HasLocAlloc)
                    _a.Lea(8, Reg.RSP, new Addr(Reg.RBP, -_saved * 8));
                else if (_frameSize != 0)
                    _a.Alu(AluOp.Add, 8, Reg.RSP, _frameSize);
                foreach (Reg r in (ReadOnlySpan<Reg>)[Reg.RBX, Reg.R12, Reg.R13, Reg.R14, Reg.R15])
                {
                    if ((_callee >> (int)r & 1) != 0)
                        _a.Pop(r);
                }
                _a.Pop(Reg.RBP);
            }
            if (ret)
                _a.Ret();
            else
                _watcher?.From(_a.Position, Origin.Ins, _trace?.Current.Item2 ?? 0);
        }

        // ---------- Блоки ----------

        private readonly List<(Label At, int Il)> _lines = [];

        private void Body()
        {
            int funclet = -1;
            Label bodyStart = default;
            bool filter = false;
            for (int n = 0; n < _ra.Order.Length; n++)
            {
                Block b = _ra.Order[n];
                _block = b;
                if (b.Funclet != funclet)
                {
                    if (funclet >= 0)
                        Close(funclet, bodyStart, filter);
                    funclet = b.Funclet;
                    filter = b.IsFilter;
                    bodyStart = _a.Mark();
                    if (funclet == 0)
                    {
                        Prolog();
                    }
                    else
                    {
                        _unwind.Reset();
                        int start = _a.Position;
                        _watcher?.From(start, Origin.Prolog);
                        Allocate(_funcletSize, start);
                    }
                    _falls = true;
                }
                Enter(b.Funclet, b.Try);
                bool empty = Trivial(b);
                // Адрес возврата не должен совпасть с целью чужого перехода: там живо другое.
                // И с началом любого блока, где останавливать можно везде: там названо уже другое, а в пустом — то, что при вызове названо не было.
                int first = b.From >> 2;
                if (_lastReturn == _a.Position && (b.Preds.Count > 1 || _full))
                {
                    _watcher?.From(_a.Position, Origin.Pad);
                    _a.Nop();
                    // По адресу возврата живо всё, что было живо в конце прошлого блока: его конец — после nop.
                    if (_full)
                    {
                        Label after = _a.Mark();
                        for (int k = first - 1; k >= 0; k--)
                        {
                            _marks[k].E = after;
                            if (_marks[k].Call)
                                break;
                        }
                    }
                }
                _a.Bind(_blocks[b.Id]);
                _flagsAt = -1;
                // Все переходы идут мимо пустых блоков, и проваливаются тоже сквозь них.
                if (empty)
                {
                    Label here = _a.Mark();
                    _marks[first] = new Mark { S = here, B = here, E = here };
                    continue;
                }
                if (b.IsHandlerEntry)
                    CatchArg(b);
                for (int id = b.First; id != 0; id = _f.Ins[id].Next)
                {
                    int index = _ra.Index[id];
                    _pos = index * 4;
                    ref Mark m = ref _marks[index];
                    m.S = _full ? _a.Mark() : default;
                    if (_watcher != null)
                    {
                        _watcher.From(_a.Position, Origin.Start, id);
                        if (index == first)
                            Moves(_ra.Start, b.Order, false);
                        _watcher.From(_a.Position, Origin.Before, id);
                        Moves(_ra.Before, index, false);
                        _watcher.From(_a.Position, Origin.Edge, id);
                    }
                    else
                    {
                        if (index == first)
                            Moves(_ra.Start, b.Order, false);
                        Moves(_ra.Before, index, false);
                    }
                    int moved = _a.Position;
                    Moves(_ra.Edge, index, false);
                    bool edge = _a.Position != moved;
                    _watcher?.From(_a.Position, Origin.Ins, id);
                    m.B = _full ? _a.Mark() : default;
                    _marks[index].First = index == first;
                    _marks[index].Edge = edge;
                    int emitted = _a.Emitted;
                    ref Ins i = ref _f.Ins[id];
                    if (_f.Lined && _f.Lines[id] is >= 0 and var il && (_lines.Count == 0 || _lines[^1].Il != il))
                        _lines.Add((_a.Mark(), il));
                    if (!i.Has(InsFlags.Folded))
                        Emit(id);
                    _watcher?.From(_a.Position, Origin.After, id);
                    if (i.Op is not (Op.Param or Op.CatchArg))
                        Moves(_ra.After, index, true);
                    _marks[index].E = _full ? _a.Mark() : default;
                    _marks[index].Single = _a.Emitted - emitted <= 1 && i.Op != Op.TlsAddr;
                }
            }
            Close(funclet, bodyStart, filter);
        }

        private void Enter(int funclet, int tryId)
        {
            Label here = _a.Mark();
            if (_pieces.Count != 0)
            {
                Region last = _pieces[^1];
                if (last.Funclet == funclet && last.Try == tryId && !last.To.IsValid)
                    return;
                if (!last.To.IsValid)
                {
                    last.To = here;
                    _pieces[^1] = last;
                }
            }
            _pieces.Add(new Region { Funclet = funclet, Try = tryId, From = here, To = Label.None });
        }

        // Бросающие вызовы проверок собраны в конце тела, по одному на область try.
        private void Close(int funclet, Label start, bool filter)
        {
            for (int k = 0; k < _throws.Count; k++)
            {
                (int fn, int t, CorInfoHelpFunc helper, Label label) = _throws[k];
                if (fn != funclet)
                    continue;
                Enter(funclet, t);
                _watcher?.From(_a.Position, Origin.Throw);
                _a.Bind(label);
                _a.Call(_ee.DHelper(helper));
                _throwReturns.Add(_a.Mark());
                _a.Int3();
            }
            Label end = _a.Mark();
            Region last = _pieces[^1];
            last.To = end;
            _pieces[^1] = last;
            _bodies.Add((funclet, start, end, _unwind.Finish().ToArray(), filter));
            _falls = false;
        }

        // В обработчике исключение приходит в rdi.
        private void CatchArg(Block b)
        {
            for (int id = b.First; id != 0; id = _f.Ins[id].Next)
            {
                if (_f.Ins[id].Op != Op.CatchArg)
                    continue;
                int to = _ra.At(id, b.From);
                _watcher?.From(_a.Position, Origin.Catch, id);
                if (to != RegAlloc.None)
                    MoveLoc(to, (int)Reg.RDI, Ty.Ref);
                if (id != b.First)
                    throw new InvalidOperationException("исключение берут не первой инструкцией обработчика");
                _watcher?.From(_a.Position, Origin.After, id);
                Moves(_ra.After, b.From >> 2, true);
                return;
            }
        }

        /// <summary>Блок из одного перехода без перестановок.</summary>
        private bool Trivial(Block b) => _trivial[b.Id];
        private bool[] _trivial = [];

        private bool IsTrivial(Block b)
        {
            if (b.First != b.Last || b.Succ.Length != 1 || _f.Ins[b.Last].Op != Op.Jump || b.IsLoopHead || b.IsHandlerEntry || b.ReloadsFrame || b.Id == 0)
                return false;
            int index = b.From >> 2;
            return _ra.Start[b.Order] == 0 && _ra.Before[index] == 0 && _ra.Edge[index] == 0 && _ra.After[index] == 0;
        }

        private Block Target(int id)
        {
            Block b = _f.Blocks[id];
            for (int guard = 0; Trivial(b); guard++)
                b = guard <= _f.Blocks.Count ? _f.Blocks[b.Succ[0]] : throw new InvalidOperationException("кольцо пустых блоков");
            return b;
        }

        // Следующий блок, в который можно просто провалиться. Пустые блоки по пути ничего не занимают.
        private bool Next(Block target)
        {
            for (int n = _block.Order + 1; n < _ra.Order.Length; n++)
            {
                Block b = _ra.Order[n];
                if (b.Funclet != _block.Funclet)
                    return false;
                if (b == target)
                    return true;
                if (!Trivial(b))
                    return false;
            }
            return false;
        }

        private void Jump(Block target)
        {
            if (Next(target))
            {
                _falls = true;
                return;
            }
            _a.Jmp(_blocks[target.Id]);
            _falls = false;
        }

        // ---------- Перестановки ----------

        private readonly List<Move> _pending = [];

        private void Moves(int[] where, int index, bool after)
        {
            int at = where[index];
            if (at == 0)
                return;
            _pending.Clear();
            for (; at != 0; at = _ra.Moves[at].Next)
                _pending.Add(_ra.Moves[at]);
            where[index] = 0;
            Shuffle();
        }

        private readonly List<Step> _steps = [];

        private void Shuffle()
        {
            Shuffler.Order(_pending, _steps);
            foreach (Step step in _steps)
            {
                Move m = step.Move;
                _watcher?.Step(_a.Position, step);
                if (m.Leaf != 0)
                    LeafTo(m.To, m.Leaf);
                else
                    MoveLoc(m.To, m.From, m.Ty, step.Through);
                _watcher?.StepEnd(_a.Position);
            }
        }

        private Addr SlotAddr(int loc) => new(Reg.RBP, _slotBase + _ra.SlotWord[loc - RegAlloc.FirstSlot] * 8);

        private void MoveLoc(int to, int from, Ty ty, int through = -1)
        {
            if (to == from)
                return;
            if (to < 16)
            {
                if (from < 16)
                    _a.Mov(ty.Is64() ? 8 : 4, (Reg)to, (Reg)from);
                else if (from < 32)
                    _a.Movd(ty.Size(), (Reg)to, (Xmm)(from - 16));
                else
                    _a.Mov(ty.Is64() ? 8 : 4, (Reg)to, SlotAddr(from));
            }
            else if (to < 32)
            {
                var x = (Xmm)(to - 16);
                if (from < 16)
                    _a.Movd(ty.Size(), x, (Reg)from);
                else if (from < 32)
                    _a.Vec(SseOp.Movaps, 16, x, (Xmm)(from - 16));
                else
                    LoadX(x, SlotAddr(from), ty);
            }
            else if (from < 16)
            {
                _a.Mov(ty.Is64() ? 8 : 4, SlotAddr(to), (Reg)from);
            }
            else if (from < 32)
            {
                StoreX(SlotAddr(to), (Xmm)(from - 16), ty);
            }
            else if (through < 0 ? ty.IsXmm() : through == Shuffler.ScratchX)
            {
                // Из кадра в кадр.
                LoadX(ScratchX, SlotAddr(from), ty.IsInt() ? Ty.F64 : ty);
                StoreX(SlotAddr(to), ScratchX, ty.IsInt() ? Ty.F64 : ty);
            }
            else
            {
                _a.Mov(ty.Size(), Scratch, SlotAddr(from));
                _a.Mov(ty.Size(), SlotAddr(to), Scratch);
            }
        }

        private void LoadX(Xmm to, in Addr from, Ty ty)
        {
            switch (ty)
            {
                case Ty.F32: _a.Vec(SseOp.Movss, 16, to, from); break;
                case Ty.F64: _a.Vec(SseOp.Movsd, 16, to, from); break;
                case Ty.V128: _a.Vec(SseOp.Movups, 16, to, from); break;
                default: throw new NotSupportedYet("вектор " + ty);
            }
        }

        private void StoreX(in Addr to, Xmm from, Ty ty)
        {
            switch (ty)
            {
                case Ty.F32: _a.Vec(SseOp.MovssMr, 16, from, to); break;
                case Ty.F64: _a.Vec(SseOp.MovsdMr, 16, from, to); break;
                case Ty.V128: _a.Vec(SseOp.MovupsMr, 16, from, to); break;
                default: throw new NotSupportedYet("вектор " + ty);
            }
        }

        /// <summary>Константа или адрес прямо в место назначения. Флаги не меняются, если flags.</summary>
        private void LeafTo(int to, int leaf, bool keepFlags = false)
        {
            ref Ins i = ref _f.Ins[leaf];
            switch (i.Op)
            {
                case Op.Const:
                    if (to < 16)
                    {
                        if (i.Imm == 0 && !keepFlags)
                            _a.Zero((Reg)to);
                        else if (i.Ty == Ty.I32)
                            _a.MovImm((Reg)to, (uint)i.Imm);
                        else
                            _a.MovImm((Reg)to, i.Imm);
                    }
                    else if (Lowering.IsImm(i))
                    {
                        _a.Mov(i.Ty.Is64() ? 8 : 4, SlotAddr(to), (int)i.Imm);
                    }
                    else
                    {
                        ViaScratch(to, leaf);
                    }
                    return;
                case Op.SymAddr:
                    if (to < 16)
                        _a.Lea(8, (Reg)to, Addr.Rip(i.Sym, checked((int)i.Imm)));
                    else
                        ViaScratch(to, leaf);
                    return;
                case Op.LclAddr:
                    if (to < 16)
                        _a.Lea(8, (Reg)to, VarAddr(i.A, i.Imm));
                    else
                        ViaScratch(to, leaf);
                    return;
                case Op.ConstF:
                    if (to >= 32)
                    {
                        if (i.Ty == Ty.F32 || i.Imm == (int)i.Imm)
                        {
                            _a.Mov(i.Ty == Ty.F32 ? 4 : 8, SlotAddr(to), (int)i.Imm);
                            return;
                        }
                        LoadX(ScratchX, FloatConst(i), i.Ty);
                        StoreX(SlotAddr(to), ScratchX, i.Ty);
                    }
                    else if (i.Imm == 0)
                    {
                        _a.Vec(SseOp.Xorps, 16, (Xmm)(to - 16), (Xmm)(to - 16), (Xmm)(to - 16));
                    }
                    else
                    {
                        LoadX((Xmm)(to - 16), FloatConst(i), i.Ty);
                    }
                    return;
                case Op.ConstV:
                    if (to < 32)
                    {
                        VecConstTo((Xmm)(to - 16), i);
                    }
                    else
                    {
                        VecConstTo(ScratchX, i);
                        StoreX(SlotAddr(to), ScratchX, i.Ty);
                    }
                    return;
                default:
                    throw new InvalidOperationException("не константа: " + i.Op);
            }
        }

        private void ViaScratch(int to, int leaf)
        {
            LeafTo((int)Scratch, leaf, true);
            _a.Mov(8, SlotAddr(to), Scratch);
        }

        private Addr VarAddr(int var, long offset)
        {
            ref Var v = ref _f.Vars[var];
            if (!v.HasFrame)
                throw new InvalidOperationException("переменная без места в кадре");
            return new Addr(Reg.RBP, checked(v.Frame + (int)offset));
        }

        // ---------- Константы ----------

        private Addr FloatConst(in Ins i) => i.Ty == Ty.F32 ? Data(BitConverter.GetBytes((int)i.Imm)) : Data(BitConverter.GetBytes(i.Imm));

        private Addr Data(ReadOnlySpan<byte> bytes)
        {
            _dataNode ??= _ee.DReadOnlyNode();
            int size = bytes.Length;
            if (size == 16)
                _dataAlign = 16;
            for (int at = 0; at + size <= _dataSize; at += size)
            {
                if (_data.AsSpan(at, size).SequenceEqual(bytes) && !InTable(at, size))
                    return Addr.Rip(_dataNode, at);
            }
            int place = Reserve(size, size);
            bytes.CopyTo(_data.AsSpan(place));
            return Addr.Rip(_dataNode, place);
        }

        private bool InTable(int at, int size)
        {
            foreach ((int from, Label[] targets) in _tables)
            {
                if (at < from + targets.Length * 4 && at + size > from)
                    return true;
            }
            return false;
        }

        private int Reserve(int size, int align)
        {
            int at = _dataSize + align - 1 & -align;
            while (at + size > _data.Length)
                Array.Resize(ref _data, _data.Length * 2);
            _data.AsSpan(_dataSize, at + size - _dataSize).Clear();
            _dataSize = at + size;
            _trace?.Constant(at, size);
            return at;
        }

        // ---------- Публикация ----------

        private void Publish()
        {
            byte[] code = _a.Code.ToArray();
            _watcher?.Finished(code, _a.Relocs);
            _trace?.Code(code, _a.Starts, _a.Final, _a.Relocs);
            foreach (ref readonly Reloc r in _a.Relocs)
            {
                RelocType type = r.Kind switch
                {
                    RelocKind.Rel32 => RelocType.IMAGE_REL_BASED_REL32,
                    RelocKind.Dir64 => RelocType.IMAGE_REL_BASED_DIR64,
                    RelocKind.TlsGd => RelocType.IMAGE_REL_TLSGD,
                    _ => throw new NotSupportedYet("перемещение " + r.Kind),
                };
                _ee.DCodeReloc(r.Offset, type, (ISymbolNode)r.Target);
            }
            foreach ((int at, Label[] targets) in _tables)
            {
                for (int k = 0; k < targets.Length; k++)
                    BinaryPrimitives.WriteInt32LittleEndian(_data.AsSpan(at + k * 4), _a.OffsetOf(targets[k]));
            }
            if (_dataNode != null)
                _ee.DReadOnlyData(_data.AsSpan(0, _dataSize).ToArray(), _dataAlign);
            if (_f.AsyncStates != 0)
            {
                var resume = new int[_f.AsyncStates];
                for (int k = 0; k < resume.Length; k++)
                    resume[k] = _resumed[k] ? _a.OffsetOf(_resume[k]) : 0;
                _ee.DResumeInfo(resume);
            }
            if (_trace != null)
                TraceData();
            var frames = new FrameInfo[_bodies.Count];
            for (int k = 0; k < frames.Length; k++)
            {
                (int funclet, Label start, Label end, byte[] unwind, bool filter) = _bodies[k];
                FrameInfoFlags flags = funclet == 0 ? (_f.ReverseFrame >= 0 ? FrameInfoFlags.ReversePInvoke : 0) : filter ? FrameInfoFlags.Filter : FrameInfoFlags.Handler;
                frames[k] = new FrameInfo(flags, _a.OffsetOf(start), _a.OffsetOf(end), unwind);
            }
            CORINFO_EH_CLAUSE[] clauses = Clauses();
            byte[] gc = GcInfo(code.Length);
            _trace?.GcEnd(gc);
            _trace?.Unwind(frames, _bodies.ConvertAll(body => body.Funclet));
            _trace?.Clauses(clauses);
            _ee.DPublish(code, 16, gc, frames, clauses, _f.Lined ? [.. _lines.ConvertAll(line => new DebugLocInfo(_a.OffsetOf(line.At), line.Il))] : null);
        }

        private void TraceData()
        {
            var blocks = new List<(int, int)>();
            foreach (Block b in _ra.Order)
                blocks.Add((b.Id, _a.OffsetOf(_blocks[b.Id])));
            _trace.Blocks(blocks);
            _trace.Data(_dataNode, _data.AsSpan(0, _dataSize), _dataAlign, _tables.ConvertAll(table => (table.At, Array.ConvertAll(table.Targets, _a.OffsetOf))));
            var saved = new List<Reg>();
            foreach (Reg r in (ReadOnlySpan<Reg>)[Reg.R15, Reg.R14, Reg.R13, Reg.R12, Reg.RBX])
            {
                if ((_callee >> (int)r & 1) != 0)
                    saved.Add(r);
            }
            var slots = new List<(int, int)>();
            for (int k = 0; k < _ra.Slots.Count; k++)
                slots.Add((_ra.Slots[k].Size, _slotBase + _ra.SlotWord[k] * 8));
            _trace.Frame(_frame, _f.HasLocAlloc, saved, _frameSize, _outgoing, _funcletSize, _zeroFrom, _zeroTo, _gcVars, slots);
        }

        private int Home(EhClause eh) => eh.EnclosingHandler < 0 ? 0 : eh.InFilter ? _f.Eh[eh.EnclosingHandler].FilterFunclet : _f.Eh[eh.EnclosingHandler].Funclet;

        private CORINFO_EH_CLAUSE[] Clauses()
        {
            if (_bodies.Count == 1)
                return null;
            var result = new List<CORINFO_EH_CLAUSE>();
            // Внутренние области идут раньше внешних: глубина вложенности по цепочке try и обработчиков.
            var order = new List<int>();
            for (int k = 0; k < _f.Eh.Count; k++)
            {
                if (_f.Eh[k].SameTryAs < 0)
                    order.Add(k);
            }
            order.Sort((x, y) =>
            {
                int d = Depth(y) - Depth(x);
                return d != 0 ? d : x - y;
            });
            foreach (int first in order)
            {
                EhClause eh = _f.Eh[first];
                int home = Home(eh);
                int from = -1, to = -1;
                foreach (Region p in _pieces)
                {
                    bool inside = false;
                    if (p.Funclet == home)
                    {
                        for (int t = p.Try; t >= 0 && !inside; t = _f.Eh[t].EnclosingTry)
                            inside = t == first;
                    }
                    int a = _a.OffsetOf(p.From), b = _a.OffsetOf(p.To);
                    if (!inside || a == b)
                    {
                        if (a == b)
                            continue;
                        Flush();
                        continue;
                    }
                    if (from >= 0 && to == a)
                    {
                        to = b;
                        continue;
                    }
                    Flush();
                    (from, to) = (a, b);
                }
                Flush();

                void Flush()
                {
                    if (from < 0)
                        return;
                    bool next = false;
                    for (int k = first; k < _f.Eh.Count; k++)
                    {
                        EhClause c = _f.Eh[k];
                        if (k != first && c.SameTryAs != first)
                            continue;
                        (int start, int end) = Range(c.Funclet);
                        if (start < 0)
                            throw new NotSupportedYet("обработчик без кода");
                        var clause = new CORINFO_EH_CLAUSE
                        {
                            Flags = c.Kind switch
                            {
                                EhKind.Catch => CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_NONE, EhKind.Filter => CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FILTER,
                                EhKind.Finally => CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FINALLY, _ => CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_FAULT,
                            },
                            TryOffset = (uint)from, TryLength = (uint)to, HandlerOffset = (uint)start, HandlerLength = (uint)end, ClassTokenOrOffset = (uint)c.ClassToken,
                        };
                        if (c.Kind == EhKind.Filter)
                            clause.ClassTokenOrOffset = (uint)Range(c.FilterFunclet).Start;
                        if (next)
                            clause.Flags |= CORINFO_EH_CLAUSE_FLAGS.CORINFO_EH_CLAUSE_SAMETRY;
                        next = true;
                        result.Add(clause);
                    }
                    from = to = -1;
                }
            }
            return result.Count == 0 ? null : [.. result];
        }

        private int Depth(int clause)
        {
            int depth = 0;
            for (EhClause eh = _f.Eh[clause]; ;)
            {
                int up = eh.EnclosingTry;
                // Вложенный в обработчик try лежит глубже самого обработчика.
                if (eh.EnclosingHandler >= 0 && (up < 0 || !Inside(up, eh.EnclosingHandler)))
                    up = eh.EnclosingHandler;
                if (up < 0 || ++depth > 200)
                    return depth;
                eh = _f.Eh[up];
            }
        }

        // Лежит ли try внутри этого обработчика.
        private bool Inside(int tryId, int handler) => _f.Eh[tryId].EnclosingHandler == handler;

        private (int Start, int End) Range(int funclet)
        {
            foreach ((int id, Label start, Label end, _, _) in _bodies)
            {
                if (id == funclet)
                    return (_a.OffsetOf(start), _a.OffsetOf(end));
            }
            return (-1, -1);
        }

        // ---------- Сборщик мусора ----------

        private int[] _slotId = [];
        private readonly List<int> _sites = [];

        private byte[] GcInfo(int length)
        {
            _gc.Reset(length);
            if (_frame)
                _gc.FrameRegister = (int)Reg.RBP;
            _gc.ReportOnlyLeaf = _bodies.Count > 1;
            if (_f.ReverseFrame >= 0)
                _gc.ReversePInvokeSlot = VarAddr(_f.ReverseFrame, 0).Disp;
            foreach (int v in _gcVars)
            {
                ref Var var = ref _f.Vars[v];
                GcSlotFlags pin = GcSlotFlags.Untracked | (var.Pinned ? GcSlotFlags.Pinned : 0);
                if (var.Ty == Ty.Struct)
                {
                    foreach (int at in var.Type.GcRefs)
                        _gc.Stack(GcStackBase.Frame, var.Frame + at, pin);
                    foreach (int at in var.Type.GcByRefs)
                        _gc.Stack(GcStackBase.Frame, var.Frame + at, pin | GcSlotFlags.Interior);
                }
                else
                {
                    _gc.Stack(GcStackBase.Frame, var.Frame, pin | (var.Ty == Ty.ByRef ? GcSlotFlags.Interior : 0));
                }
            }
            if (_full)
                Interruptible(length);
            else
                SafePoints();
            _trace?.Gc(_gc);
            return _gc.Finish().ToArray();
        }

        private int GcSlot(int loc, Ty ty)
        {
            GcSlotFlags flags = ty == Ty.ByRef ? GcSlotFlags.Interior : 0;
            if (loc < 16)
                return _gc.Register((Reg)loc, flags);
            Addr at = SlotAddr(loc);
            return _gc.Stack(GcStackBase.Frame, at.Disp, flags);
        }

        private void SafePoints()
        {
            _sites.Clear();
            for (int n = 0; n < _ra.InsTotal; n++)
            {
                if (_marks[n].Call && !_marks[n].NoSafePoint)
                    _sites.Add(n);
            }
            // Сначала заводятся все места, потом известен размер множеств.
            var live = new List<(int Site, int Slot)>();
            _ra.ForGc((k, start, end) =>
            {
                ref RegAlloc.Interval i = ref _ra.Intervals[k];
                Ty ty = _f.Ins[i.Value].Ty;
                bool saved = _ra.StoreAtDef[i.Parent] && i.Loc < 32;
                for (int s = Lower(start); s < _sites.Count && _sites[s] * 4 + 1 < end; s++)
                {
                    int pos = _sites[s] * 4 + 1;
                    if (pos < start)
                        continue;
                    live.Add((s, GcSlot(i.Loc, ty)));
                    if (saved)
                        live.Add((s, GcSlot(_ra.HomeSlot(i.Parent), ty)));
                }
            });
            for (int s = 0; s < _sites.Count; s++)
            {
                byte r = _marks[_sites[s]].Result;
                if ((r & 3) != 0)
                    live.Add((s, _gc.Register(Reg.RAX, (r & 2) != 0 ? GcSlotFlags.Interior : 0)));
                if ((r & 12) != 0)
                    live.Add((s, _gc.Register(Reg.RDX, (r & 8) != 0 ? GcSlotFlags.Interior : 0)));
                if ((r & 16) != 0)
                    live.Add((s, _gc.Register(Reg.RCX, 0)));
            }
            int words = Math.Max(1, _gc.SlotCount + 63 >> 6);
            int total = _sites.Count + _throwReturns.Count;
            var sets = new ulong[words * Math.Max(1, total)];
            foreach ((int s, int slot) in live)
                sets[s * words + (slot >> 6)] |= 1UL << (slot & 63);
            var points = new (int Offset, int Set)[total];
            for (int s = 0; s < _sites.Count; s++)
                points[s] = (_a.OffsetOf(_marks[_sites[s]].R), s);
            for (int s = 0; s < _throwReturns.Count; s++)
                points[_sites.Count + s] = (_a.OffsetOf(_throwReturns[s]), _sites.Count + s);
            Array.Sort(points);
            foreach ((int offset, int set) in points)
                _gc.SafePoint(offset, sets.AsSpan(set * words, words));

            int Lower(int start)
            {
                int lo = 0, hi = _sites.Count;
                while (lo < hi)
                {
                    int mid = lo + hi >> 1;
                    if (_sites[mid] * 4 + 1 < start)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                return lo;
            }
        }

        // Позиция распределителя в адрес: до инструкции — её начало после перестановок, дальше — её конец.
        private int Offset(int pos)
        {
            int n = pos >> 2;
            if (n >= _ra.InsTotal)
                return _a.OffsetOf(_marks[_ra.InsTotal - 1].E);
            if ((pos & 3) == 0)
                return _a.OffsetOf(_marks[n].B);
            if ((pos & 3) == 1 && _marks[n].Call)
                return _a.OffsetOf(_marks[n].R);
            return _a.OffsetOf(_marks[n].E);
        }

        private void Interruptible(int length)
        {
            var on = new List<(int Slot, int From, int To)>();
            _ra.ForGc((k, start, end) =>
            {
                ref RegAlloc.Interval i = ref _ra.Intervals[k];
                Ty ty = _f.Ins[i.Value].Ty;
                // Разрез посреди инструкции копирует значение перед ней: с этого места его читают уже из двух мест.
                int from = Offset(start == i.Start && _ra.Copied(k) ? start & ~3 : start), to = EndOffset(end);
                Live(from, to, GcSlot(i.Loc, ty));
                if (_ra.StoreAtDef[i.Parent] && i.Loc < 32)
                {
                    // До самой записи в кадре мусор. В цикле её адрес бывает больше адресов, где место уже читают, поэтому только в её куске.
                    int store = _ra.StoreIndex[i.Parent];
                    if (store * 4 + 2 >= start && store * 4 + 2 < end)
                        from = Math.Max(from, _a.OffsetOf(_marks[store].E));
                    Live(from, to, GcSlot(_ra.HomeSlot(i.Parent), ty));
                }
            });
            for (int n = 0; n < _ra.InsTotal; n++)
            {
                byte r = _marks[n].Result;
                if (r == 0 || !_marks[n].Call)
                    continue;
                int from = _a.OffsetOf(_marks[n].R), to = _a.OffsetOf(_marks[n].E);
                if ((r & 3) != 0)
                    Live(from, to, _gc.Register(Reg.RAX, (r & 2) != 0 ? GcSlotFlags.Interior : 0));
                if ((r & 12) != 0)
                    Live(from, to, _gc.Register(Reg.RDX, (r & 8) != 0 ? GcSlotFlags.Interior : 0));
                if ((r & 16) != 0)
                    Live(from, to, _gc.Register(Reg.RCX, 0));
            }
            // Куски разных значений в одном месте бывают внахлёст, а конец одного не должен закрыть другой: сначала объединение.
            on.Sort((x, y) => x.Slot != y.Slot ? x.Slot - y.Slot : x.From - y.From);
            for (int k = 0; k < on.Count;)
            {
                (int slot, int from, int to) = on[k];
                for (k++; k < on.Count && on[k].Slot == slot && on[k].From <= to; k++)
                    to = Math.Max(to, on[k].To);
                _gc.SetLive(from, slot, true);
                _gc.SetLive(to, slot, false);
            }

            void Live(int from, int to, int slot)
            {
                if (from < to)
                    on.Add((slot, from, to));
            }

            // Прерывать можно на границах инструкций промежуточного кода и сразу после вызовов.
            // Конец участка — конец его собственной инструкции: дальше могут стоять перестановки, посреди которых описание неверно.
            var points = new List<(int Offset, int End)>();
            for (int n = 0; n < _ra.InsTotal; n++)
            {
                ref Mark m = ref _marks[n];
                int s = _a.OffsetOf(m.S), b = _a.OffsetOf(m.B), e = m.Single ? Math.Max(b + 1, _a.OffsetOf(m.E)) : b + 1;
                // Без своего кода (пустой блок, переход к следующему) это адрес чужой инструкции: прежние места тут уже не названы, новые ещё не названы.
                if (s == b && _a.OffsetOf(m.E) == s)
                    continue;
                if (s == b || !m.First)
                    points.Add((s, s == b ? e : s + 1));
                // После перестановок на ребре живы уже регистры следующего блока, а описаны ещё прежние: на самом переходе прерывать нельзя.
                if (s != b && !m.Edge)
                    points.Add((b, e));
                if (m.Call && !m.NoSafePoint)
                    points.Add((_a.OffsetOf(m.R), _a.OffsetOf(m.R) + 1));
            }
            foreach (Label label in _throwReturns)
                points.Add((_a.OffsetOf(label), _a.OffsetOf(label) + 1));
            points.Sort((x, y) => x.Offset - y.Offset);
            int prolog = _a.OffsetOf(_prologMark), open = -1, end = 0;
            for (int k = 0; k < points.Count; k++)
            {
                (int at, int stop) = points[k];
                if (at < prolog || at >= length)
                    continue;
                if (open >= 0 && at > end)
                {
                    _gc.Range(open, end - open);
                    open = -1;
                }
                if (open < 0)
                    open = at;
                end = Math.Max(end, Math.Min(stop, length));
            }
            if (open >= 0)
                _gc.Range(open, end - open);
        }

        // Конец жизни на границе блока — это конец его последней инструкции, а не начало следующего блока.
        private int EndOffset(int pos)
        {
            int n = pos >> 2;
            if ((pos & 3) == 0 && n > 0 && (n >= _ra.InsTotal || _marks[n].First))
                return _a.OffsetOf(_marks[n - 1].E);
            return Offset(pos);
        }

        private Label _prologMark;
    }
}
