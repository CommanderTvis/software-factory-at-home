//! Что значит «заменить место в тексте» и когда это верно.
//! What it means to replace the place in a text, and when that is right. A person reads this file after worktree_theorem.rs.
use vstd::prelude::*;

verus! {

/// One thing that is different in the two worktrees: the folder, the folder as JSON writes it, the commit, a hash.
pub struct Pair {
    pub from: Seq<u8>,
    pub to: Seq<u8>,
    /// A folder: `/repo/a` is not meant in `/repo/ab` and in `/repo/a.old`.
    pub is_path: bool,
}

/// With such a byte after it, the name of a folder goes on.
pub open spec fn goes_on(b: u8) -> bool {
    ||| 48 <= b <= 57
    ||| 65 <= b <= 90
    ||| 97 <= b <= 122
    ||| b == 95
    ||| b == 45
    ||| b == 46
    ||| b >= 128
}

/// This name of the other place stands in the text at `at`.
pub open spec fn stands(text: Seq<u8>, at: int, pair: Pair) -> bool {
    let end = at + pair.from.len();
    &&& pair.from.len() > 0
    &&& 0 <= at
    &&& end <= text.len()
    &&& text.subrange(at, end) == pair.from
    &&& (pair.is_path && end < text.len() ==> !goes_on(text[end]))
}

/// The first of the pairs from `k` on whose name stands there; their number if none does.
pub open spec fn which(text: Seq<u8>, at: int, pairs: Seq<Pair>, k: int) -> int
    decreases pairs.len() - k,
{
    if k >= pairs.len() || k < 0 { pairs.len() as int } else if stands(text, at, pairs[k]) { k } else { which(text, at, pairs, k + 1) }
}

/// The text from `at` on, read from left to right, with every name of the other place replaced. `Relocation.Replace` computes this.
pub open spec fn replaced(text: Seq<u8>, at: int, pairs: Seq<Pair>) -> Seq<u8>
    decreases text.len() - at,
{
    if at < 0 || at >= text.len() {
        Seq::empty()
    } else {
        let k = which(text, at, pairs, 0);
        if 0 <= k < pairs.len() && 0 < pairs[k].from.len() <= text.len() - at {
            pairs[k].to + replaced(text, at + pairs[k].from.len(), pairs)
        } else {
            seq![text[at]] + replaced(text, at + 1, pairs)
        }
    }
}

/// How a tool puts a text together: bytes that are the same everywhere, and names of the place.
pub enum Piece {
    Same(u8),
    Place(int),
}

pub open spec fn one(piece: Piece, pairs: Seq<Pair>, is_here: bool) -> Seq<u8> {
    match piece {
        Piece::Same(b) => seq![b],
        Piece::Place(k) => if is_here { pairs[k].to } else { pairs[k].from },
    }
}

/// What the tool writes there and what it writes here.
pub open spec fn written(pieces: Seq<Piece>, pairs: Seq<Pair>, is_here: bool) -> Seq<u8>
    decreases pieces.len(),
{
    if pieces.len() == 0 { Seq::empty() } else { one(pieces[0], pairs, is_here) + written(pieces.skip(1), pairs, is_here) }
}

/// ASSUMPTION "the place is recognised": in what the tool wrote there, a name of the place is found where the tool put one and nowhere else.
/// `Relocation.IsNamed`, `IsCut` and the refusals of `Neighbour.cs` are there to keep it.
pub open spec fn is_recognised(pieces: Seq<Piece>, pairs: Seq<Pair>) -> bool {
    let text = written(pieces, pairs, false);
    forall|j: int| 0 <= j < pieces.len() ==> which(text, written(pieces.take(j), pairs, false).len() as int, pairs, 0) == (match #[trigger] pieces[j] {
        Piece::Same(_) => pairs.len() as int,
        Piece::Place(k) => k,
    })
}

/// THE THEOREM "relocation": replacing the names in what the tool wrote there gives exactly what it writes here.
/// Proven in relocate.rs as `relocation_is_right`.
pub open spec fn relocation_is_correct(pieces: Seq<Piece>, pairs: Seq<Pair>) -> bool {
    replaced(written(pieces, pairs, false), 0, pairs) == written(pieces, pairs, true)
}

} // verus!
