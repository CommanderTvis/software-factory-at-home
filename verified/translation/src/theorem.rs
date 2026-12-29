// What an accepted translation means. This file, il.rs, x64.rs and word.rs are all that a person has to read:
// if the checker says yes, the statement below holds, whoever wrote the machine code and the certificate.
//
// Настоящие ошибки, которые это исключает: перепутанный порядок параллельных пересылок на границе блоков, 32-битная
// инструкция вместо 64-битной, условие со знаком вместо беззнакового, потерянная проверка переполнения или деления,
// испорченный rbx после возврата, свёртка цикла, который больше не кончается.
use crate::check::*;
use crate::il::*;
use crate::word::*;
use crate::x64::*;
use vstd::prelude::*;

verus! {

/// The result of at most n steps of the IL method, if it ends within them.
pub open spec fn il_run(m: Method, u: Unspecified, s: IlState, n: nat) -> Option<Outcome>
    decreases n,
{
    if n == 0 { None } else {
        match il_step(m, u, s) { IlStep::Next(t) => il_run(m, u, t, (n - 1) as nat), IlStep::Done(o) => Some(o), IlStep::Stuck => None }
    }
}

/// How the machine code ends: it returns with this processor state, or it throws.
pub ghost enum End { Return(Cpu), Throw(Exn) }

/// The result of at most n instructions of the machine code, if it ends within them.
pub open spec fn mc_run(code: Code, c: Cpu, n: nat) -> Option<End>
    decreases n,
{
    if n == 0 { None } else {
        match step(code, c) { Step::Next(d) => mc_run(code, d, (n - 1) as nat), Step::Return(d) => Some(End::Return(d)), Step::Throw(e) => Some(End::Throw(e)), Step::Stuck => None }
    }
}

/// Bytes of a declared type, and the size of its value on the IL stack.
pub open spec fn bytes_of(ty: Ty) -> u8 { match ty { Ty::I1 | Ty::U1 => 1, Ty::I2 | Ty::U2 => 2, Ty::I4 => 4, Ty::I8 => 8 } }
pub open spec fn stack_size(ty: Ty) -> u8 { if ty == Ty::I8 { 8 } else { 4 } }

/// The arguments are values of their declared types.
pub open spec fn args_ok(m: Method, args: Seq<Val>) -> bool {
    args.len() == m.args.len() && forall|i: int| 0 <= i < args.len() ==> narrow(m.args@[i], #[trigger] args[i]) == Some(args[i])
}

/// A local starts as zero; without .locals init its first value is one of the answers the standard leaves open.
pub open spec fn first_local(m: Method, u: Unspecified, i: int) -> Val {
    let ty = m.locals@[i];
    if m.zeroed { val(stack_size(ty), 0) } else { narrow(ty, val(stack_size(ty), (u.local)(i)))->0 }
}

/// The IL method starts at its first byte with an empty stack.
pub open spec fn il_start(m: Method, u: Unspecified, args: Seq<Val>) -> IlState {
    IlState { pc: 0, args, locals: Seq::new(m.locals@.len(), |i: int| first_local(m, u, i)), stack: Seq::empty() }
}

/// The register of integer argument i (System V): rdi, rsi, rdx, rcx, r8, r9.
pub open spec fn arg_reg(i: int) -> u8 { if i == 0 { 7 } else if i == 1 { 6 } else if i == 2 { 2 } else if i == 3 { 1 } else if i == 4 { 8 } else { 9 } }

/// How many low bytes of its register an argument fills: its declared size, or 4 when the compiler that made the code has
/// callers extend small arguments to 32 bits. The code of the callers is not checked for that here.
pub open spec fn passed(m: Method, ty: Ty) -> u8 { if m.extended { stack_size(ty) } else { bytes_of(ty) } }

/// The method is called: arguments are in registers, bits above the passed bytes may be anything, the stack is aligned
/// and has room for the frame; other registers, flags and the contents of the frame are arbitrary.
pub open spec fn mc_start(m: Method, args: Seq<Val>, c: Cpu) -> bool {
    &&& c.pc == 0 && c.regs.len() == 16 && c.frame.len() == FRAME_WORDS
    &&& c.reg(RSP) == c.top && c.top % 16 == 8 && c.top >= 8 * FRAME_WORDS && c.top + 8 <= 0xffff_ffff_ffff_ffff
    &&& args.len() <= 6
    &&& forall|i: int| 0 <= i < args.len() ==> trunc(passed(m, m.args@[i]), c.reg(arg_reg(i))) == trunc(passed(m, m.args@[i]), word_of(#[trigger] args[i]))
}

/// Registers a method must give back unchanged: rbx, rbp, r12 to r15.
pub open spec fn callee_saved(r: u8) -> bool { r == 3 || r == 5 || 12 <= r <= 15 }

/// The machine code ended as the IL did: the same value in rax (its low half for int32), saved registers and rsp
/// restored; or the same exception.
pub open spec fn same_end(start: Cpu, o: Outcome, end: End) -> bool {
    match (o, end) {
        (Outcome::Return(v), End::Return(c)) => {
            &&& c.reg(RSP) == start.top + 8
            &&& forall|r: u8| #[trigger] callee_saved(r) ==> c.reg(r) == start.reg(r)
            &&& match v { Some(v) => trunc(size_of(v), c.reg(RAX)) == word_of(v), None => true }
        },
        (Outcome::Throw(e), End::Throw(f)) => e == f,
        _ => false,
    }
}

/// The machine code from c ends as outcome o says.
pub open spec fn ends(code: Code, start: Cpu, c: Cpu, o: Outcome) -> bool {
    exists|k: nat| (#[trigger] mc_run(code, c, k)) is Some && same_end(start, o, mc_run(code, c, k)->0)
}

/// Whenever the IL method ends, the machine code ends too, and in the same way, for every argument, caller and stack.
/// Nothing is said about IL that runs forever or is invalid.
pub open spec fn implements(m: Method, u: Unspecified, code: Code) -> bool {
    forall|args: Seq<Val>, c: Cpu, n: nat|
        #[trigger] mc_start(m, args, c) && args_ok(m, args) && (#[trigger] il_run(m, u, il_start(m, u, args), n)) is Some
            ==> ends(code, c, c, il_run(m, u, il_start(m, u, args), n)->0)
}

/// The machine code does what the IL does, for some choice of the answers that the standard leaves open.
pub open spec fn correct(m: Method, code: Code) -> bool {
    exists|u: Unspecified| #[trigger] implements(m, u, code)
}

/// The theorem: what the checker accepts is correct. The certificate is only a hint; a wrong one cannot make this false.
pub fn accept(m: &Method, code: &Code, hint: &Vec<Cut>) -> (yes: bool)
    ensures yes ==> correct(*m, *code),
{
    check(m, code, hint)
}

} // verus!
