//! Замена места в тексте: программа, доказательство, что она считает `replaced`, и теорема о переносе.
use crate::relocate_theorem::*;
use vstd::prelude::*;

verus! {

pub struct Names {
    pub from: Vec<u8>,
    pub to: Vec<u8>,
    pub is_path: bool,
}

impl View for Names {
    type V = Pair;

    open spec fn view(&self) -> Pair {
        Pair { from: self.from@, to: self.to@, is_path: self.is_path }
    }
}

pub open spec fn all(pairs: Seq<Names>) -> Seq<Pair> {
    Seq::new(pairs.len(), |i: int| pairs[i]@)
}

fn is_here(text: &Vec<u8>, at: usize, pair: &Names) -> (yes: bool)
    requires
        at <= text@.len(),
    ensures
        yes == stands(text@, at as int, pair@),
{
    let size = pair.from.len();
    if size == 0 || size > text.len() - at {
        return false;
    }
    assert(text@.len() == text.len());
    let mut i = 0;
    while i < size
        invariant
            size == pair.from@.len(),
            text@.len() <= usize::MAX,
            at + size <= text@.len(),
            0 <= i <= size,
            forall|j: int| 0 <= j < i ==> text@[at + j] == #[trigger] pair.from@[j],
        decreases size - i,
    {
        if text[at + i] != pair.from[i] {
            assert(text@.subrange(at as int, at + size)[i as int] != pair.from@[i as int]);
            return false;
        }
        i += 1;
    }
    assert(text@.subrange(at as int, at + size) =~= pair.from@);
    if pair.is_path && at + size < text.len() {
        let b = text[at + size];
        let more = (48 <= b && b <= 57) || (65 <= b && b <= 90) || (97 <= b && b <= 122) || b == 95 || b == 45 || b == 46 || b >= 128;
        return !more;
    }
    true
}

/// То же, что `Relocation.Replace` в Relocation.cs для текста в UTF-8.
pub fn replace(text: &Vec<u8>, pairs: &Vec<Names>) -> (result: Vec<u8>)
    ensures
        result@ == replaced(text@, 0, all(pairs@)),
{
    let mut result: Vec<u8> = Vec::new();
    let mut at = 0;
    while at < text.len()
        invariant
            0 <= at <= text@.len(),
            result@ + replaced(text@, at as int, all(pairs@)) == replaced(text@, 0, all(pairs@)),
        decreases text@.len() - at,
    {
        let mut k = 0;
        while k < pairs.len() && !is_here(text, at, &pairs[k])
            invariant
                at < text@.len(),
                0 <= k <= pairs@.len(),
                which(text@, at as int, all(pairs@), 0) == which(text@, at as int, all(pairs@), k as int),
            decreases pairs@.len() - k,
        {
            k += 1;
        }
        let ghost was = result@;
        let ghost rest = replaced(text@, at as int, all(pairs@));
        if k < pairs.len() {
            assert(stands(text@, at as int, all(pairs@)[k as int]));
            assert(which(text@, at as int, all(pairs@), 0) == k);
            let mut to = pairs[k].to.clone();
            assert(to@ =~= pairs@[k as int].to@);
            result.append(&mut to);
            at += pairs[k].from.len();
            assert(result@ + replaced(text@, at as int, all(pairs@)) =~= was + rest);
        } else {
            assert(which(text@, at as int, all(pairs@), 0) == pairs@.len());
            result.push(text[at]);
            at += 1;
            assert(result@ + replaced(text@, at as int, all(pairs@)) =~= was + rest);
        }
    }
    assert(result@ + replaced(text@, at as int, all(pairs@)) =~= result@);
    result
}

/// Текст — это начало и остальное.
proof fn lemma_split(pieces: Seq<Piece>, pairs: Seq<Pair>, is_here: bool, j: int)
    requires
        0 <= j <= pieces.len(),
    ensures
        written(pieces, pairs, is_here) == written(pieces.take(j), pairs, is_here) + written(pieces.skip(j), pairs, is_here),
    decreases j,
{
    if j == 0 {
        assert(pieces.take(0) =~= Seq::empty());
        assert(pieces.skip(0) =~= pieces);
        assert(written(pieces, pairs, is_here) =~= Seq::<u8>::empty() + written(pieces, pairs, is_here));
    } else {
        lemma_split(pieces.skip(1), pairs, is_here, j - 1);
        assert(pieces.take(j).skip(1) =~= pieces.skip(1).take(j - 1));
        assert(pieces.skip(1).skip(j - 1) =~= pieces.skip(j));
        assert(pieces.take(j)[0] == pieces[0]);
        assert(written(pieces, pairs, is_here) =~= written(pieces.take(j), pairs, is_here) + written(pieces.skip(j), pairs, is_here));
    }
}

proof fn lemma_from(pieces: Seq<Piece>, pairs: Seq<Pair>, j: int)
    requires
        0 <= j <= pieces.len(),
        is_recognised(pieces, pairs),
        forall|i: int| 0 <= i < pieces.len() ==> (#[trigger] pieces[i] matches Piece::Place(k) ==> 0 <= k < pairs.len()),
    ensures
        replaced(written(pieces, pairs, false), written(pieces.take(j), pairs, false).len() as int, pairs) == written(pieces.skip(j), pairs, true),
    decreases pieces.len() - j,
{
    let text = written(pieces, pairs, false);
    let at = written(pieces.take(j), pairs, false).len() as int;
    lemma_split(pieces, pairs, false, j);
    if j == pieces.len() {
        assert(pieces.skip(j).len() == 0);
        assert(replaced(text, at, pairs) =~= written(pieces.skip(j), pairs, true));
    } else {
        lemma_from(pieces, pairs, j + 1);
        lemma_split(pieces.take(j + 1), pairs, false, j);
        assert(pieces.take(j + 1).take(j) =~= pieces.take(j));
        let last = pieces.take(j + 1).skip(j);
        assert(last.len() == 1 && last[0] == pieces[j]);
        assert(last.skip(1).len() == 0);
        assert(written(last.skip(1), pairs, false) =~= Seq::empty());
        assert(written(last, pairs, false) == one(last[0], pairs, false) + written(last.skip(1), pairs, false));
        assert(written(last, pairs, false) =~= one(pieces[j], pairs, false));
        assert(pieces.skip(j).skip(1) =~= pieces.skip(j + 1));
        assert(pieces.skip(j)[0] == pieces[j]);
        assert(written(pieces.skip(j), pairs, false) == one(pieces[j], pairs, false) + written(pieces.skip(j + 1), pairs, false));
        match pieces[j] {
            Piece::Same(b) => {
                assert(text[at] == b);
            }
            Piece::Place(k) => {
                lemma_which(text, at, pairs, 0);
            }
        }
        assert(replaced(text, at, pairs) =~= written(pieces.skip(j), pairs, true));
    }
}

proof fn lemma_which(text: Seq<u8>, at: int, pairs: Seq<Pair>, k: int)
    requires
        0 <= k <= pairs.len(),
    ensures
        which(text, at, pairs, k) < pairs.len() ==> 0 <= which(text, at, pairs, k) && stands(text, at, pairs[which(text, at, pairs, k)]),
    decreases pairs.len() - k,
{
    if k < pairs.len() && !stands(text, at, pairs[k]) {
        lemma_which(text, at, pairs, k + 1);
    }
}

/// Теорема о переносе.
pub proof fn relocation_is_right(pieces: Seq<Piece>, pairs: Seq<Pair>)
    requires
        is_recognised(pieces, pairs),
        forall|i: int| 0 <= i < pieces.len() ==> (#[trigger] pieces[i] matches Piece::Place(k) ==> 0 <= k < pairs.len()),
    ensures
        relocation_is_correct(pieces, pairs),
{
    lemma_from(pieces, pairs, 0);
    assert(pieces.take(0) =~= Seq::empty());
    assert(pieces.skip(0) =~= pieces);
}

} // verus!
