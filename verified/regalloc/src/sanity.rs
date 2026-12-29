// Теорема не пуста: есть метод, для которого доказано обратное.
use crate::theorem::*;
use vstd::prelude::*;

verus! {

/// The parameter arrives in rax, but the only instruction reads it in rcx.
pub fn wrong_method() -> (m: Method)
    ensures !faithful(m),
{
    let mut defs: Vec<Def> = Vec::new();
    defs.push(Def { value: 1, place: 0, width: 8 });
    let mut uses: Vec<Use> = Vec::new();
    uses.push(Use { value: 1, place: 64, width: 8, late: false });
    let mut code: Vec<Ins> = Vec::new();
    code.push(Ins { copies: Vec::new(), uses, destroys: Vec::new(), defs: Vec::new() });
    let mut blocks: Vec<Block> = Vec::new();
    blocks.push(Block { phis: Vec::new(), code, next: Vec::new() });
    let mut roots: Vec<Root> = Vec::new();
    roots.push(Root { block: 0, defs });
    let m = Method { blocks, roots };
    proof {
        let one: Bytes = |i: int| 1u8;
        let world: World = |i: int| 0;
        let u = Unknown {
            act: |b: int, i: int, x: Seq<Seq<u8>>, w: World| Outcome { results: Seq::empty(), world: w, go: Go::On },
            constant: |k: int| one,
            deliver: |k: int, w: World| seq![one],
            junk: |now: int, a: int| 0u8,
        };
        let values: Values = |v: int| one;
        reveal_with_fuel(define, 2);
        reveal_with_fuel(stored, 2);
        reveal_with_fuel(copied, 2);
        if faithful(m) {
            assert(agree_after(u, m, values, world, 0));
            let s = meaning_after(u, m, values, world, 0);
            let t = code_after(u, m, world, 0);
            let i = ins_at(m, s.position);
            assert(running(m, s.position));
            assert(meant_operands(s, i)[0][0] == 1);
            assert(found_operands(u, t, i)[0][0] == 0);
        }
    }
    m
}

} // verus!
