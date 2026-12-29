// Проверка самой теоремы: correct отвергает хоть что-то. Без этого пустое определение «всё верно» прошло бы все доказательства.
use crate::il::*;
use crate::theorem::*;
use crate::word::*;
use crate::x64::*;
use vstd::prelude::*;

verus! {

proof fn il_reads(code: Vec<u8>)
    requires code@ == seq![0x17u8, 0x2a],
    ensures il_decode(&code, 0) == Some(IlDecoded { ins: Il::Const(Val::I4(1)), next: 1 }), il_decode(&code, 1) == Some(IlDecoded { ins: Il::Ret, next: 2 }),
{}

proof fn ret_reads(code: Vec<u8>)
    requires code@ == seq![0xc3u8],
    ensures decode(&code, 0) == Some(Decoded { ins: Ins::Ret, next: 1 }),
{
    assert(0xc3u8 & 0xf0 != 0x40 && 0u8 & 8 == 0) by (bit_vector);
    assert(byte(&code, 0) == 0xc3);
    assert(decode_plain(&code, 0, 0xc3, 0, 4) == Some(Decoded { ins: Ins::Ret, next: 1 }));
}

proof fn il_ends(m: Method, u: Unspecified, s0: IlState)
    requires m.ret == Some(Ty::I4), m.code@ == seq![0x17u8, 0x2a], s0.pc == 0, s0.stack.len() == 0,
    ensures il_run(m, u, s0, 2) == Some(Outcome::Return(Some(Val::I4(1)))),
{
    hide(s_il_decode);
    il_reads(m.code);
    let s1 = IlState { pc: 1, stack: seq![Val::I4(1)], ..s0 };
    assert(s0.stack.push(Val::I4(1)) =~= s1.stack);
    assert(il_step(m, u, s0) == IlStep::Next(s1));
    assert(il_step(m, u, s1) == IlStep::Done(Outcome::Return(Some(Val::I4(1)))));
    reveal_with_fuel(il_run, 3);
}

/// `return 1` compiled to a bare `ret`, which returns whatever rax had, is not correct.
pub proof fn a_forgotten_result_is_not_correct(m: Method, code: Code)
    requires
        m.args@.len() == 0, m.locals@.len() == 0, m.ret == Some(Ty::I4),
        m.code@ == seq![0x17u8, 0x2a],
        code.bytes@ == seq![0xc3u8],
    ensures !correct(m, code),
{
    hide(il_step);
    hide(il_run);
    hide(s_decode);
    ret_reads(code.bytes);
    let c = Cpu { pc: 0, regs: Seq::new(16, |r: int| if r == 4 { 0x10008u64 } else { 0 }), flags: arbitrary(), top: 0x10008, frame: Seq::new(FRAME_WORDS as nat, |i: int| Word::Empty) };
    let args = Seq::<Val>::empty();
    let o = Outcome::Return(Some(Val::I4(1)));
    let d = c.at(1).set(8, RSP, 0x10010);
    assert(step(code, c) == Step::Return(d));
    assert(d.reg(RAX) == 0);
    assert(0u64 & 0xffff_ffff == 0) by (bit_vector);
    assert(!ends(code, c, c, o)) by {
        assert forall|k: nat| (#[trigger] mc_run(code, c, k)) is Some implies !same_end(c, o, mc_run(code, c, k)->0) by {
            assert(k > 0);
            assert(mc_run(code, c, k) == Some(End::Return(d)));
        }
    }
    assert forall|u: Unspecified| !#[trigger] implements(m, u, code) by {
        il_ends(m, u, il_start(m, u, args));
        assert(mc_start(m, args, c));
        assert(args_ok(m, args));
        assert(il_run(m, u, il_start(m, u, args), 2) is Some);
    }
}

} // verus!
