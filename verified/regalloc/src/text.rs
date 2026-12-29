// Чтение записи метода. Доверенный код: теорема говорит о том, что здесь прочитано. Формат — в README.md.
use crate::theorem::*;

pub struct Record {
    pub name: String,
    pub method: Method,
    /// Слова после # у инструкций, только для сообщений.
    pub labels: Vec<Vec<String>>,
}

fn number(s: &str) -> Result<u32, String> {
    s.parse().map_err(|_| format!("не число: {s}"))
}

/// «значение@место:ширина», вместо места бывает «-».
fn triple(s: &str) -> Result<(u32, u32, u32), String> {
    let (value, rest) = s.split_once('@').ok_or_else(|| format!("нет @: {s}"))?;
    let (place, width) = rest.split_once(':').ok_or_else(|| format!("нет ширины: {s}"))?;
    Ok((number(value)?, if place == "-" { NOWHERE } else { number(place)? }, number(width)?))
}

fn def(s: &str) -> Result<Def, String> {
    let (value, place, width) = triple(s)?;
    Ok(Def { value, place, width })
}

fn instruction(words: &[&str], copies: Vec<Copy>) -> Result<Ins, String> {
    let mut i = Ins { copies, uses: vec![], destroys: vec![], defs: vec![] };
    for word in words {
        let (kind, rest) = word.split_at_checked(1).ok_or("пустое слово")?;
        match kind {
            "<" | "~" => {
                let (value, place, width) = triple(rest)?;
                i.uses.push(Use { value, place, width, late: kind == "~" });
            }
            "!" => {
                let (from, to) = rest.split_once('-').ok_or_else(|| format!("нет границ: {word}"))?;
                i.destroys.push(Span { from: number(from)?, to: number(to)? });
            }
            ">" => i.defs.push(def(rest)?),
            _ => return Err(format!("непонятное слово {word}")),
        }
    }
    Ok(i)
}

/// Читает один метод, начиная со строки после «method имя», до «end».
fn method<'a>(lines: &mut impl Iterator<Item = &'a str>, name: &str) -> Result<Record, String> {
    let mut m = Method { blocks: vec![], roots: vec![] };
    let mut labels: Vec<Vec<String>> = vec![];
    let mut copies = vec![];
    loop {
        let line = lines.next().ok_or("нет end")?;
        let (line, label) = line.split_once(" #").unwrap_or((line, ""));
        let words: Vec<&str> = line.split_ascii_whitespace().collect();
        let Some((&kind, words)) = words.split_first() else { return Err("пустая строка".into()) };
        if !copies.is_empty() && !matches!(kind, "c" | "i") {
            return Err("копии не перед инструкцией".into());
        }
        match (kind, m.blocks.last_mut()) {
            ("root", _) => m.roots.push(Root {
                block: number(words.first().ok_or("корень без блока")?)?,
                defs: words[1..].iter().map(|w| def(w)).collect::<Result<_, _>>()?,
            }),
            ("block", _) => {
                m.blocks.push(Block { phis: vec![], code: vec![], next: vec![] });
                labels.push(vec![]);
            }
            ("phi", Some(b)) => b.phis.push(Phi {
                value: number(words.first().ok_or("phi без значения")?)?,
                args: words[1..]
                    .iter()
                    .map(|w| Ok(if let Some(k) = w.strip_prefix('c') { Arg::Constant(number(k)?) } else { Arg::Value(number(w)?) }))
                    .collect::<Result<_, String>>()?,
            }),
            ("c", Some(_)) => {
                let [from, to, width] = words else { return Err("у копии три слова".into()) };
                let from = if let Some(k) = from.strip_prefix('c') { Source::Constant(number(k)?) } else { Source::Place(number(from)?) };
                copies.push(Copy { from, to: number(to)?, width: number(width)? });
            }
            ("i", Some(b)) => {
                b.code.push(instruction(words, std::mem::take(&mut copies))?);
                labels.last_mut().expect("блок уже начат").push(label.into());
            }
            ("next", Some(b)) => {
                let (to, arg) = words.first().and_then(|w| w.split_once('/')).ok_or("next без номера")?;
                b.next.push(Edge { to: number(to)?, arg: number(arg)? });
            }
            ("end", _) => return Ok(Record { name: name.into(), method: m, labels }),
            _ => return Err(format!("непонятная строка {line}")),
        }
    }
}

/// Все методы текста по очереди. Ошибка записи называет метод.
pub fn read(text: &str) -> impl Iterator<Item = Result<Record, String>> + use<'_> {
    let mut lines = text.lines();
    std::iter::from_fn(move || {
        let line = lines.next()?;
        Some(match line.strip_prefix("method ") {
            Some(name) => method(&mut lines, name).map_err(|e| format!("{name}: {e}")),
            None => Err(format!("ожидался method, а не {line}")),
        })
    })
}
