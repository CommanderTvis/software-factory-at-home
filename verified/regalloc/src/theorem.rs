// The only file a person has to read. It says what "the register allocation of a method is right" means.
//
// One method is described twice in the same structure: what the program means (values, phis) and what the
// allocator made of it (places, copies, destroyed places). Two machines run the two descriptions side by side.
// The checker (check.rs) is proven to accept a method only if the machines can never be told apart.
use vstd::prelude::*;

verus! {

// ---------- The method, as the exporter writes it ----------

/// Every register and the spill area of the frame are bytes of one line of numbers:
/// register r begins at 64 * r (0-15 general, 16-31 vector), the spill area begins at FRAME.
pub const FRAME: u32 = 2048;

/// The place of a result that nobody stored.
pub const NOWHERE: u32 = u32::MAX;

/// Where a copy takes its bytes: from a place, or from a constant that the instruction itself holds.
#[derive(Clone, Copy, PartialEq, Eq, Debug, Structural)]
pub enum Source {
    Place(u32),
    Constant(u32),
}

/// One machine move: `width` bytes. Moves are listed one by one, in the order in which they were emitted.
#[derive(Clone, Copy, Debug)]
pub struct Copy {
    pub from: Source,
    pub to: u32,
    pub width: u32,
}

/// An instruction reads `width` bytes of `value` at `place`. A late operand is read after the instruction
/// has already destroyed registers and begun to write its results.
#[derive(Clone, Copy, Debug)]
pub struct Use {
    pub value: u32,
    pub place: u32,
    pub width: u32,
    pub late: bool,
}

/// An instruction makes `value` and leaves its `width` bytes at `place`.
#[derive(Clone, Copy, Debug)]
pub struct Def {
    pub value: u32,
    pub place: u32,
    pub width: u32,
}

/// Bytes `from .. to` that an instruction destroys.
#[derive(Clone, Copy, Debug)]
pub struct Span {
    pub from: u32,
    pub to: u32,
}

/// The copies in front of an instruction, then the instruction.
#[derive(Debug)]
pub struct Ins {
    pub copies: Vec<Copy>,
    pub uses: Vec<Use>,
    pub destroys: Vec<Span>,
    pub defs: Vec<Def>,
}

/// What a phi takes on one way into its block.
#[derive(Clone, Copy, PartialEq, Eq, Debug, Structural)]
pub enum Arg {
    Value(u32),
    Constant(u32),
}

/// On entry into the block `value` becomes the argument that belongs to the way taken.
#[derive(Debug)]
pub struct Phi {
    pub value: u32,
    pub args: Vec<Arg>,
}

/// A way to block `to`, where the phis take their argument number `arg`.
#[derive(Clone, Copy, Debug)]
pub struct Edge {
    pub to: u32,
    pub arg: u32,
}

#[derive(Debug)]
pub struct Block {
    pub phis: Vec<Phi>,
    pub code: Vec<Ins>,
    pub next: Vec<Edge>,
}

/// A block entered from outside: the method itself, an exception handler, the continuation after a handler.
/// The caller or the runtime delivers `defs` (parameters, the exception); nothing else survives.
#[derive(Debug)]
pub struct Root {
    pub block: u32,
    pub defs: Vec<Def>,
}

/// Root number 0 is the entry of the method.
#[derive(Debug)]
pub struct Method {
    pub blocks: Vec<Block>,
    pub roots: Vec<Root>,
}

// ---------- What we do not know, and therefore allow to be anything ----------

/// The bytes that begin at some place, or the bytes of a value.
pub type Bytes = spec_fn(int) -> u8;

/// Everything outside of registers and spill area: heap, locals in the frame, files, other threads.
pub type World = spec_fn(int) -> int;

/// Where control goes after an instruction.
pub enum Go {
    /// To the next instruction, or from the last instruction of a block out of the method.
    On,
    /// From the last instruction of a block along `next[k]`.
    Edge(int),
    /// An exception or a handler takes over: to `roots[k]`, from any instruction.
    Root(int),
}

pub struct Outcome {
    pub results: Seq<Bytes>,
    pub world: World,
    pub go: Go,
}

/// The unknown part of a run. The theorem holds for every choice of these functions.
pub struct Unknown {
    /// What instruction `index` of `block` does with these operands in this world.
    pub act: spec_fn(int, int, Seq<Seq<u8>>, World) -> Outcome,
    /// The bytes of constant k: a number, or an address that does not change during the run.
    pub constant: spec_fn(int) -> Bytes,
    /// What the caller or the runtime delivers at root k.
    pub deliver: spec_fn(int, World) -> Seq<Bytes>,
    /// What is found at a place that was destroyed: any byte, another one at each moment.
    pub junk: spec_fn(int, int) -> u8,
}

// ---------- The first machine: the meaning of the program, without places ----------

pub type Values = spec_fn(int) -> Bytes;

/// The first `width` bytes.
pub open spec fn low(b: Bytes, width: int) -> Seq<u8> {
    Seq::new(width as nat, |i: int| b(i))
}

/// The first `n` results become the values of an instruction.
pub open spec fn define(old: Values, defs: Seq<Def>, results: Seq<Bytes>, n: nat) -> Values
    decreases n,
{
    if n == 0 {
        old
    } else {
        let before = define(old, defs, results, (n - 1) as nat);
        |v: int| if v == defs[n - 1].value { results[n - 1] } else { before(v) }
    }
}

pub open spec fn arg_bytes(u: Unknown, old: Values, a: Arg) -> Bytes {
    match a {
        Arg::Value(v) => old(v as int),
        Arg::Constant(k) => (u.constant)(k as int),
    }
}

/// All phis of a block take their arguments at once, from the values before the jump.
pub open spec fn enter(u: Unknown, old: Values, phis: Seq<Phi>, arg: int, n: nat) -> Values
    decreases n,
{
    if n == 0 {
        old
    } else {
        let before = enter(u, old, phis, arg, (n - 1) as nat);
        |v: int| if v == phis[n - 1].value { arg_bytes(u, old, phis[n - 1].args@[arg]) } else { before(v) }
    }
}

// ---------- The second machine: the allocated code, without values ----------

/// The bytes that begin at `place`.
pub open spec fn at(places: Bytes, place: int) -> Bytes {
    |i: int| places(place + i)
}

/// A write to a register destroys the whole register, a write to the frame only its own bytes.
pub open spec fn first_hit(place: int) -> int {
    if place < FRAME { place / 64 * 64 } else { place }
}

pub open spec fn end_hit(place: int, width: int) -> int {
    if place < FRAME && place / 64 * 64 + 64 > place + width { place / 64 * 64 + 64 } else { place + width }
}

/// Writes the first `width` bytes of `data`; the rest of a register then holds junk.
pub open spec fn write(u: Unknown, places: Bytes, now: int, place: int, width: int, data: Bytes) -> Bytes {
    |a: int|
        if place <= a < place + width {
            data(a - place)
        } else if first_hit(place) <= a < end_hit(place, width) {
            (u.junk)(now, a)
        } else {
            places(a)
        }
}

pub open spec fn destroy(u: Unknown, places: Bytes, now: int, from: int, to: int) -> Bytes {
    |a: int| if from <= a < to { (u.junk)(now, a) } else { places(a) }
}

/// The first `n` copies, one after another. Each write is a moment of its own.
pub open spec fn copied(u: Unknown, places: Bytes, now: int, copies: Seq<Copy>, n: nat) -> Bytes
    decreases n,
{
    if n == 0 {
        places
    } else {
        let before = copied(u, places, now, copies, (n - 1) as nat);
        let c = copies[n - 1];
        let data = match c.from {
            Source::Place(p) => at(before, p as int),
            Source::Constant(k) => (u.constant)(k as int),
        };
        write(u, before, now + n, c.to as int, c.width as int, data)
    }
}

/// The first `n` listed spans are destroyed.
pub open spec fn destroyed(u: Unknown, places: Bytes, now: int, spans: Seq<Span>, n: nat) -> Bytes
    decreases n,
{
    if n == 0 {
        places
    } else {
        destroy(u, destroyed(u, places, now, spans, (n - 1) as nat), now, spans[n - 1].from as int, spans[n - 1].to as int)
    }
}

/// The places of the first `n` results are destroyed. A late operand sees this state.
pub open spec fn begun(u: Unknown, places: Bytes, now: int, defs: Seq<Def>, n: nat) -> Bytes
    decreases n,
{
    if n == 0 {
        places
    } else {
        let before = begun(u, places, now, defs, (n - 1) as nat);
        let d = defs[n - 1];
        if d.place == NOWHERE {
            before
        } else {
            destroy(u, before, now, first_hit(d.place as int), end_hit(d.place as int, d.width as int))
        }
    }
}

/// The first `n` results are written to their places.
pub open spec fn stored(u: Unknown, places: Bytes, now: int, defs: Seq<Def>, results: Seq<Bytes>, n: nat) -> Bytes
    decreases n,
{
    if n == 0 {
        places
    } else {
        let before = stored(u, places, now, defs, results, (n - 1) as nat);
        let d = defs[n - 1];
        if d.place == NOWHERE {
            before
        } else {
            write(u, before, now, d.place as int, d.width as int, results[n - 1])
        }
    }
}

// ---------- One step of both ----------

/// Where a run stands. Both machines have the same kind of position and the same world.
pub struct Position {
    pub block: int,
    pub index: int,
    pub world: World,
    /// The run has left the method.
    pub done: bool,
}

pub struct Meaning {
    pub position: Position,
    pub values: Values,
}

pub struct Code {
    pub position: Position,
    pub places: Bytes,
    /// Counts the moments, so that junk can be new each time.
    pub now: int,
}

pub open spec fn ins_at(m: Method, p: Position) -> Ins {
    m.blocks@[p.block].code@[p.index]
}

/// The run is inside the method and stands at an instruction.
pub open spec fn running(m: Method, p: Position) -> bool {
    !p.done && 0 <= p.block < m.blocks@.len() && 0 <= p.index < m.blocks@[p.block].code@.len()
}

/// The next position, which depends only on the position and on the outcome.
pub open spec fn moved(m: Method, p: Position, out: Outcome) -> Position {
    let b = m.blocks@[p.block];
    match out.go {
        Go::Root(k) if 0 <= k < m.roots@.len() => Position { block: m.roots@[k].block as int, index: 0, world: out.world, done: false },
        Go::Edge(k) if p.index == b.code@.len() - 1 && 0 <= k < b.next@.len() => Position { block: b.next@[k].to as int, index: 0, world: out.world, done: false },
        _ => Position { block: p.block, index: p.index + 1, world: out.world, done: p.index == b.code@.len() - 1 },
    }
}

/// The operands that the program means.
pub open spec fn meant_operands(s: Meaning, i: Ins) -> Seq<Seq<u8>> {
    Seq::new(i.uses@.len(), |k: int| low((s.values)(i.uses@[k].value as int), i.uses@[k].width as int))
}

/// The places after the copies in front of the instruction.
pub open spec fn ready(u: Unknown, s: Code, i: Ins) -> Bytes {
    copied(u, s.places, s.now, i.copies@, i.copies@.len())
}

/// The places after the instruction destroyed what it destroys, before it writes its results.
pub open spec fn broken(u: Unknown, s: Code, i: Ins) -> Bytes {
    let now = s.now + i.copies@.len() + 1;
    begun(u, destroyed(u, ready(u, s, i), now, i.destroys@, i.destroys@.len()), now, i.defs@, i.defs@.len())
}

/// The operands that the machine code finds: early ones after the copies, late ones after the destruction.
pub open spec fn found_operands(u: Unknown, s: Code, i: Ins) -> Seq<Seq<u8>> {
    Seq::new(i.uses@.len(), |k: int| low(at(if i.uses@[k].late { broken(u, s, i) } else { ready(u, s, i) }, i.uses@[k].place as int), i.uses@[k].width as int))
}

pub open spec fn enter_root_meaning(u: Unknown, m: Method, k: int, values: Values, world: World) -> Values {
    define(values, m.roots@[k].defs@, (u.deliver)(k, world), m.roots@[k].defs@.len())
}

/// At a root every place holds junk, then the delivered values are put where the caller or the runtime puts them.
pub open spec fn enter_root_code(u: Unknown, m: Method, k: int, now: int, world: World) -> Bytes {
    stored(u, |a: int| (u.junk)(now, a), now + 1, m.roots@[k].defs@, (u.deliver)(k, world), m.roots@[k].defs@.len())
}

pub open spec fn step_meaning(u: Unknown, m: Method, s: Meaning) -> Meaning {
    if !running(m, s.position) {
        s
    } else {
        let p = s.position;
        let b = m.blocks@[p.block];
        let i = ins_at(m, p);
        let out = (u.act)(p.block, p.index, meant_operands(s, i), p.world);
        let after = define(s.values, i.defs@, out.results, i.defs@.len());
        Meaning {
            position: moved(m, p, out),
            values: match out.go {
                Go::Root(k) if 0 <= k < m.roots@.len() => enter_root_meaning(u, m, k, after, out.world),
                Go::Edge(k) if p.index == b.code@.len() - 1 && 0 <= k < b.next@.len() => {
                    let phis = m.blocks@[b.next@[k].to as int].phis@;
                    enter(u, after, phis, b.next@[k].arg as int, phis.len())
                },
                _ => after,
            },
        }
    }
}

pub open spec fn step_code(u: Unknown, m: Method, s: Code) -> Code {
    if !running(m, s.position) {
        s
    } else {
        let p = s.position;
        let i = ins_at(m, p);
        let out = (u.act)(p.block, p.index, found_operands(u, s, i), p.world);
        let now = s.now + i.copies@.len() + 2;
        Code {
            position: moved(m, p, out),
            places: match out.go {
                Go::Root(k) if 0 <= k < m.roots@.len() => enter_root_code(u, m, k, now + 1, out.world),
                _ => stored(u, broken(u, s, i), now, i.defs@, out.results, i.defs@.len()),
            },
            now: now + 3,
        }
    }
}

// ---------- The theorem ----------

pub open spec fn start(m: Method, world: World) -> Position {
    Position { block: m.roots@[0].block as int, index: 0, world, done: false }
}

pub open spec fn meaning_after(u: Unknown, m: Method, values: Values, world: World, n: nat) -> Meaning
    decreases n,
{
    if n == 0 {
        Meaning { position: start(m, world), values: enter_root_meaning(u, m, 0, values, world) }
    } else {
        step_meaning(u, m, meaning_after(u, m, values, world, (n - 1) as nat))
    }
}

pub open spec fn code_after(u: Unknown, m: Method, world: World, n: nat) -> Code
    decreases n,
{
    if n == 0 {
        Code { position: start(m, world), places: enter_root_code(u, m, 0, 0, world), now: 2 }
    } else {
        step_code(u, m, code_after(u, m, world, (n - 1) as nat))
    }
}

/// After n steps both runs stand at the same instruction in the same world, and the allocated code finds
/// for this instruction exactly the operands that the program means.
pub open spec fn agree_after(u: Unknown, m: Method, values: Values, world: World, n: nat) -> bool {
    let s = meaning_after(u, m, values, world, n);
    let t = code_after(u, m, world, n);
    &&& s.position == t.position
    &&& running(m, s.position) ==> meant_operands(s, ins_at(m, s.position)) == found_operands(u, t, ins_at(m, t.position))
}

/// THE THEOREM (proven for the function `check` in check.rs, which has this as its postcondition):
/// if the checker accepts a method, then for all behaviours of instructions, caller, runtime and junk, for
/// every start and every number of steps, the allocated code does what the program means.
pub open spec fn faithful(m: Method) -> bool {
    forall|u: Unknown, values: Values, world: World, n: nat| agree_after(u, m, values, world, n)
}

} // verus!
