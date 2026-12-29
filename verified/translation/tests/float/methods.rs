//! Исполнитель методов, где целые и дробные числа вперемешку: общие инструкции берёт из il.rs и run.rs, дробные — из il_float.rs.
//! Так же их соединит il_execute, когда дробные значения войдут в Val.
#![allow(dead_code)]

use verified_translation::il::*;
use verified_translation::il_float::*;
use verified_translation::run::*;

#[derive(Copy, Clone, PartialEq, Debug)]
pub enum Any { Int(Val), Float(FloatVal) }

#[derive(Copy, Clone, PartialEq, Debug)]
pub enum Kind { Int(Ty), Float(u8) }

pub struct Mixed { pub args: Vec<Kind>, pub locals: Vec<Kind>, pub ret: Kind, pub code: Vec<u8> }

pub fn kind(text: &str) -> Option<Kind> {
    Some(match text { "R4" => Kind::Float(4), "R8" => Kind::Float(8), _ => Kind::Int(verified_translation::text::ty(text)?) })
}

/// Значение из битов, расширенных до 64 знаком или нулями.
pub fn value(kind: Kind, bits: u64) -> Any {
    match kind {
        Kind::Float(size) => Any::Float(float_exact(size, bits)),
        Kind::Int(ty) => Any::Int(narrow_x(ty, if ty == Ty::I8 { Val::I8(bits) } else { Val::I4(bits as u32) }).unwrap()),
    }
}

/// `типы аргументов|типы переменных|обнулены ли|ответ|байты IL`.
pub fn method(fields: &[&str]) -> Option<Mixed> {
    let kinds = |text: &str| text.split(',').filter(|t| !t.is_empty()).map(kind).collect::<Option<Vec<_>>>();
    if fields[2].contains('e') { return None; }
    Some(Mixed { args: kinds(fields[0])?, locals: kinds(fields[1])?, ret: kind(fields[3])?, code: verified_translation::text::hex(fields[4])? })
}

fn store(kind: Kind, v: Any) -> Option<Any> {
    match (kind, v) {
        (Kind::Float(size), Any::Float(v)) => Some(Any::Float(float_to(size, v))),
        (Kind::Int(ty), Any::Int(v)) => narrow_x(ty, v).map(Any::Int),
        _ => None,
    }
}

fn pair(a: Val, b: Val) -> Option<(u8, u64, u64)> { if size_of_x(a) == size_of_x(b) { Some((size_of_x(a), word_of_x(a), word_of_x(b))) } else { None } }

/// Ответ метода: значение или исключение. None — определение молчит или шагов не хватило.
pub fn run(m: &Mixed, args: &[Any], steps: usize, ran: &mut dyn FnMut(String)) -> Option<Result<Any, Exn>> {
    let mut args = args.to_vec();
    let mut locals: Vec<Any> = m.locals.iter().map(|k| value(*k, 0)).collect();
    let mut stack: Vec<Any> = vec![];
    let mut pc = 0;
    for _ in 0..steps {
        if let Some(d) = float_il_decode(&m.code, pc) {
            ran(format!("{:?}", d.ins).split('(').next().unwrap().to_string());
            pc = d.next;
            if let FloatIl::Const(v) = d.ins { stack.push(Any::Float(v)); continue; }
            let r = match (d.ins, stack.pop()?) {
                (FloatIl::ConvR { size }, Any::Float(v)) | (FloatIl::ConvRUn { size }, Any::Float(v)) => float_to(size, v),
                (FloatIl::ConvR { size }, Any::Int(v)) => int_to_float(size, false, v),
                (FloatIl::ConvRUn { size }, Any::Int(v)) => int_to_float(size, true, v),
                (FloatIl::CkFinite, Any::Float(v)) => match float_checked(v) { Ok(v) => v, Err(e) => return Some(Err(e)) },
                _ => return None,
            };
            stack.push(Any::Float(r));
            continue;
        }
        let d = il_decode(&m.code, pc)?;
        pc = d.next;
        let float = matches!(stack.last(), Some(Any::Float(_)));
        let named = format!("{:?}", d.ins).split(' ').next().unwrap().to_string();
        let name = if named.starts_with("Bin") || named.starts_with("Cmp") { &named } else { named.split('(').next().unwrap() };
        ran(if float { format!("float {name}") } else { name.to_string() });
        match d.ins {
            Il::Nop => {},
            Il::LdArg(n) => stack.push(*args.get(n as usize)?),
            Il::LdLoc(n) => stack.push(*locals.get(n as usize)?),
            Il::StArg(n) => { let v = stack.pop()?; *args.get_mut(n as usize)? = store(*m.args.get(n as usize)?, v)?; },
            Il::StLoc(n) => { let v = stack.pop()?; *locals.get_mut(n as usize)? = store(*m.locals.get(n as usize)?, v)?; },
            Il::Const(v) => stack.push(Any::Int(v)),
            Il::Dup => stack.push(*stack.last()?),
            Il::Pop => { stack.pop()?; },
            Il::Ret => { let v = stack.pop()?; return if stack.is_empty() { store(m.ret, v).map(Ok) } else { None }; },
            Il::Br { to } => pc = to,
            Il::BrIf { on, to } => match stack.pop()? { Any::Int(v) => if (word_of_x(v) != 0) == on { pc = to }, Any::Float(_) => return None },
            Il::BrCmp { rel, .. } | Il::Cmp(rel) => {
                let yes = match (stack.pop()?, stack.pop()?) {
                    (Any::Int(b), Any::Int(a)) => { let (size, a, b) = pair(a, b)?; rel_holds_x(rel, size, a, b) },
                    (Any::Float(b), Any::Float(a)) => float_rel(rel, a, b),
                    _ => return None,
                };
                match d.ins { Il::BrCmp { to, .. } => if yes { pc = to }, _ => stack.push(Any::Int(Val::I4(yes as u32))) }
            },
            Il::Bin(op) => match (stack.pop()?, stack.pop()?) {
                (Any::Int(b), Any::Int(a)) => { let (size, a, b) = pair(a, b)?; match binary_x(op, size, a, b) { Ok(r) => stack.push(Any::Int(val_x(size, r))), Err(e) => return Some(Err(e)) } },
                (Any::Float(b), Any::Float(a)) => stack.push(Any::Float(float_binary(float_op(op)?, a, b))),
                _ => return None,
            },
            Il::Shift(op) => match (stack.pop()?, stack.pop()?) {
                (Any::Int(Val::I4(n)), Any::Int(a)) => stack.push(Any::Int(val_x(size_of_x(a), shifted_x(op, size_of_x(a), word_of_x(a), n)))),
                _ => return None,
            },
            Il::Neg => match stack.pop()? {
                Any::Int(a) => stack.push(Any::Int(val_x(size_of_x(a), word_of_x(a).wrapping_neg()))),
                Any::Float(a) => stack.push(Any::Float(float_neg(a))),
            },
            Il::Not => match stack.pop()? { Any::Int(a) => stack.push(Any::Int(val_x(size_of_x(a), !word_of_x(a)))), _ => return None },
            Il::Conv(to) => match stack.pop()? {
                Any::Int(a) => stack.push(Any::Int(converted_x(to, size_of_x(a), word_of_x(a)))),
                Any::Float(a) => stack.push(Any::Int(float_to_int(to, a))),
            },
            Il::ConvOv { to, .. } => match stack.pop()? {
                Any::Float(a) => match float_to_int_checked(to, a) { Ok(v) => stack.push(Any::Int(v)), Err(e) => return Some(Err(e)) },
                Any::Int(_) => return None,
            },
        }
    }
    None
}
