//! JSON с сохранением порядка свойств. `serde_json` его теряет, а включить там `preserve_order` значит поменять
//! поведение остальной программы. Строки без экранирования заимствуются: файлы графа бывают в десятки мегабайт.

use std::borrow::Cow;
use std::fmt::Write as _;

#[derive(Clone, Debug, PartialEq)]
pub enum Value<'a> {
    Null,
    Bool(bool),
    /// Число хранится текстом: здесь его только переписывают.
    Number(Cow<'a, str>),
    Text(Cow<'a, str>),
    List(Vec<Value<'a>>),
    Object(Vec<(Cow<'a, str>, Value<'a>)>),
}

impl<'a> Value<'a> {
    pub fn parse(text: &'a str) -> Result<Self, String> {
        let mut parser = Parser {
            text,
            bytes: text.as_bytes(),
            at: 0,
            depth: 0,
        };
        parser.skip();
        // Метка порядка байтов: её пишут редакторы на Windows.
        if text.starts_with('\u{feff}') {
            parser.at = '\u{feff}'.len_utf8();
        }
        let value = parser.value()?;
        parser.skip();
        if parser.at != parser.bytes.len() {
            return Err(parser.error("лишний текст"));
        }
        Ok(value)
    }

    pub fn get(&self, name: &str) -> Option<&Value<'a>> {
        self.entries()
            .iter()
            .find(|(key, _)| key == name)
            .map(|(_, value)| value)
    }

    /// Забирает свойство целиком, оставляя на его месте `null`.
    pub fn take(&mut self, name: &str) -> Option<Value<'a>> {
        let Self::Object(entries) = self else {
            return None;
        };
        let (_, value) = entries.iter_mut().find(|(key, _)| key == name)?;
        Some(std::mem::replace(value, Value::Null))
    }

    pub fn get_mut(&mut self, name: &str) -> Option<&mut Value<'a>> {
        self.entries_mut()
            .iter_mut()
            .find(|(key, _)| key == name)
            .map(|(_, value)| value)
    }

    pub fn entries_mut(&mut self) -> &mut [(Cow<'a, str>, Value<'a>)] {
        match self {
            Self::Object(entries) => entries,
            _ => &mut [],
        }
    }

    pub fn entries(&self) -> &[(Cow<'a, str>, Value<'a>)] {
        match self {
            Self::Object(entries) => entries,
            _ => &[],
        }
    }

    pub fn items(&self) -> &[Value<'a>] {
        match self {
            Self::List(items) => items,
            _ => &[],
        }
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            Self::Text(text) => Some(text),
            _ => None,
        }
    }

    /// Строка свойства, пустая, если свойства нет.
    pub fn text(&self, name: &str) -> &str {
        self.get(name).and_then(Value::as_str).unwrap_or_default()
    }

    pub fn flag(&self, name: &str) -> bool {
        matches!(self.get(name), Some(Value::Bool(true)))
    }

    /// Элементы свойства-массива, которые являются строками.
    pub fn texts(&self, name: &str) -> impl Iterator<Item = &str> {
        self.get(name)
            .map(Value::items)
            .unwrap_or_default()
            .iter()
            .filter_map(Value::as_str)
    }

    pub fn into_owned(self) -> Value<'static> {
        let own = |text: Cow<'a, str>| Cow::Owned(text.into_owned());
        match self {
            Self::Null => Value::Null,
            Self::Bool(value) => Value::Bool(value),
            Self::Number(text) => Value::Number(own(text)),
            Self::Text(text) => Value::Text(own(text)),
            Self::List(items) => Value::List(items.into_iter().map(Value::into_owned).collect()),
            Self::Object(entries) => Value::Object(
                entries
                    .into_iter()
                    .map(|(name, value)| (own(name), value.into_owned()))
                    .collect(),
            ),
        }
    }
}

const DEPTH: usize = 200;

struct Parser<'a> {
    text: &'a str,
    bytes: &'a [u8],
    at: usize,
    depth: usize,
}

impl<'a> Parser<'a> {
    fn error(&self, what: &str) -> String {
        format!("JSON, байт {}: {what}", self.at)
    }

    /// Пробелы и комментарии: Newtonsoft их пропускает, и в `runtime.json` они встречаются.
    fn skip(&mut self) {
        loop {
            match self.bytes.get(self.at) {
                Some(b' ' | b'\t' | b'\r' | b'\n') => self.at += 1,
                Some(b'/') if self.bytes.get(self.at + 1) == Some(&b'/') => {
                    while !matches!(self.bytes.get(self.at), None | Some(b'\n')) {
                        self.at += 1;
                    }
                }
                Some(b'/') if self.bytes.get(self.at + 1) == Some(&b'*') => {
                    let rest = &self.text[self.at + 2..];
                    self.at = rest
                        .find("*/")
                        .map_or(self.bytes.len(), |end| self.at + 2 + end + 2);
                }
                _ => return,
            }
        }
    }

    fn expect(&mut self, byte: u8) -> Result<(), String> {
        if self.bytes.get(self.at) != Some(&byte) {
            return Err(self.error(&format!("ожидался знак «{}»", byte as char)));
        }
        self.at += 1;
        Ok(())
    }

    fn value(&mut self) -> Result<Value<'a>, String> {
        self.skip();
        match self.bytes.get(self.at) {
            Some(b'{') => self.nested(Self::object),
            Some(b'[') => self.nested(Self::list),
            Some(b'"') => Ok(Value::Text(self.string()?)),
            Some(b'-' | b'0'..=b'9') => {
                let start = self.at;
                while matches!(
                    self.bytes.get(self.at),
                    Some(b'-' | b'+' | b'.' | b'e' | b'E' | b'0'..=b'9')
                ) {
                    self.at += 1;
                }
                Ok(Value::Number(Cow::Borrowed(&self.text[start..self.at])))
            }
            _ => {
                for (word, value) in [
                    ("true", Value::Bool(true)),
                    ("false", Value::Bool(false)),
                    ("null", Value::Null),
                ] {
                    if self.bytes[self.at..].starts_with(word.as_bytes()) {
                        self.at += word.len();
                        return Ok(value);
                    }
                }
                Err(self.error("ожидалось значение"))
            }
        }
    }

    fn nested(
        &mut self,
        read: fn(&mut Self) -> Result<Value<'a>, String>,
    ) -> Result<Value<'a>, String> {
        self.depth += 1;
        if self.depth > DEPTH {
            return Err(self.error("слишком глубокая вложенность"));
        }
        self.at += 1;
        let value = read(self)?;
        self.depth -= 1;
        Ok(value)
    }

    fn object(&mut self) -> Result<Value<'a>, String> {
        let mut entries = Vec::new();
        loop {
            self.skip();
            if self.bytes.get(self.at) == Some(&b'}') {
                self.at += 1;
                return Ok(Value::Object(entries));
            }
            let name = self.string()?;
            self.skip();
            self.expect(b':')?;
            entries.push((name, self.value()?));
            self.separator(b'}')?;
        }
    }

    fn list(&mut self) -> Result<Value<'a>, String> {
        let mut items = Vec::new();
        loop {
            self.skip();
            if self.bytes.get(self.at) == Some(&b']') {
                self.at += 1;
                return Ok(Value::List(items));
            }
            items.push(self.value()?);
            self.separator(b']')?;
        }
    }

    /// Запятая или конец; запятая перед концом допустима, как в Newtonsoft.
    fn separator(&mut self, end: u8) -> Result<(), String> {
        self.skip();
        match self.bytes.get(self.at) {
            Some(b',') => {
                self.at += 1;
                Ok(())
            }
            Some(byte) if *byte == end => Ok(()),
            _ => Err(self.error("ожидалась запятая или конец")),
        }
    }

    fn string(&mut self) -> Result<Cow<'a, str>, String> {
        self.expect(b'"')?;
        let start = self.at;
        let mut owned: Option<String> = None;
        let mut copied = start;
        loop {
            match self.bytes.get(self.at) {
                None => return Err(self.error("строка не закончена")),
                Some(b'"') => {
                    let rest = &self.text[copied..self.at];
                    self.at += 1;
                    return Ok(match owned {
                        None => Cow::Borrowed(rest),
                        Some(mut text) => {
                            text.push_str(rest);
                            Cow::Owned(text)
                        }
                    });
                }
                Some(b'\\') => {
                    let text = owned.get_or_insert_default();
                    text.push_str(&self.text[copied..self.at]);
                    self.at += 1;
                    let letter = self.escape()?;
                    owned.get_or_insert_default().push(letter);
                    copied = self.at;
                }
                Some(_) => self.at += 1,
            }
        }
    }

    fn escape(&mut self) -> Result<char, String> {
        let byte = self.bytes.get(self.at).copied();
        self.at += 1;
        Ok(match byte {
            Some(b'n') => '\n',
            Some(b'r') => '\r',
            Some(b't') => '\t',
            Some(b'b') => '\u{8}',
            Some(b'f') => '\u{c}',
            Some(byte @ (b'"' | b'\\' | b'/' | b'\'')) => byte as char,
            Some(b'u') => {
                let first = self.unit()?;
                if (0xd800..0xdc00).contains(&first) && self.bytes[self.at..].starts_with(b"\\u") {
                    self.at += 2;
                    let second = self.unit()?;
                    char::decode_utf16([first, second])
                        .next()
                        .and_then(Result::ok)
                        .unwrap_or('\u{fffd}')
                } else {
                    char::from_u32(u32::from(first)).unwrap_or('\u{fffd}')
                }
            }
            _ => return Err(self.error("неизвестное экранирование")),
        })
    }

    fn unit(&mut self) -> Result<u16, String> {
        let digits = self.text.get(self.at..self.at + 4);
        let unit = digits.and_then(|digits| u16::from_str_radix(digits, 16).ok());
        self.at += 4;
        unit.ok_or_else(|| self.error("неверный код символа"))
    }
}

/// Кто пишет файл: от этого зависит экранирование.
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Dialect {
    Newtonsoft,
    /// System.Text.Json с `UnsafeRelaxedJsonEscaping`.
    SystemText,
}

/// Пишет JSON сразу в текст, с отступами в два пробела или вовсе без пробелов.
pub struct Writer {
    pub out: String,
    pretty: bool,
    dialect: Dialect,
    depth: usize,
    /// В текущем объекте или массиве ещё ничего нет.
    is_empty: bool,
    has_name: bool,
}

pub const NEW_LINE: &str = if cfg!(windows) { "\r\n" } else { "\n" };

impl Writer {
    pub fn pretty(dialect: Dialect) -> Self {
        Self {
            pretty: true,
            dialect,
            ..Self::compact()
        }
    }

    pub fn compact() -> Self {
        Self {
            out: String::new(),
            pretty: false,
            dialect: Dialect::Newtonsoft,
            depth: 0,
            is_empty: true,
            has_name: false,
        }
    }

    /// Писатель части файла, которая потом встанет внутрь разделов на глубине `depth`.
    pub fn inside(dialect: Dialect, depth: usize) -> Self {
        Self {
            depth,
            ..Self::pretty(dialect)
        }
    }

    /// Вставляет такую часть: переводы строк и отступы в ней уже есть.
    pub fn fragment(&mut self, text: &str) {
        if !self.is_empty {
            self.out.push(',');
        }
        self.is_empty = false;
        self.out.push_str(text);
    }

    fn line(&mut self) {
        if self.pretty {
            self.out.push_str(NEW_LINE);
            for _ in 0..self.depth {
                self.out.push_str("  ");
            }
        }
    }

    fn next(&mut self) {
        if std::mem::take(&mut self.has_name) {
            return;
        }
        if !self.is_empty {
            self.out.push(',');
        }
        if self.depth > 0 {
            self.line();
        }
        self.is_empty = false;
    }

    pub fn name(&mut self, name: &str) {
        self.next();
        self.quoted(name);
        self.out.push_str(if self.pretty { ": " } else { ":" });
        self.has_name = true;
    }

    pub fn open(&mut self, bracket: char) {
        self.next();
        self.out.push(bracket);
        self.depth += 1;
        self.is_empty = true;
    }

    pub fn close(&mut self, bracket: char) {
        self.depth -= 1;
        if !self.is_empty {
            self.line();
        }
        self.out.push(bracket);
        self.is_empty = false;
    }

    pub fn object(&mut self, name: &str, write: impl FnOnce(&mut Self)) {
        self.name(name);
        self.open('{');
        write(self);
        self.close('}');
    }

    pub fn list<T: AsRef<str>>(&mut self, name: &str, items: impl IntoIterator<Item = T>) {
        self.name(name);
        self.open('[');
        for item in items {
            self.text(item.as_ref());
        }
        self.close(']');
    }

    pub fn text(&mut self, text: &str) {
        self.next();
        self.quoted(text);
    }

    pub fn raw(&mut self, text: &str) {
        self.next();
        self.out.push_str(text);
    }

    pub fn property(&mut self, name: &str, text: &str) {
        self.name(name);
        self.text(text);
    }

    pub fn flag(&mut self, name: &str, value: bool) {
        self.name(name);
        self.raw(if value { "true" } else { "false" });
    }

    pub fn number(&mut self, name: &str, value: impl std::fmt::Display) {
        self.name(name);
        self.raw(&value.to_string());
    }

    pub fn value(&mut self, value: &Value) {
        match value {
            Value::Null => self.raw("null"),
            Value::Bool(value) => self.raw(if *value { "true" } else { "false" }),
            Value::Number(text) => self.raw(text),
            Value::Text(text) => self.text(text),
            Value::List(items) => {
                self.open('[');
                items.iter().for_each(|item| self.value(item));
                self.close(']');
            }
            Value::Object(entries) => {
                self.open('{');
                for (name, value) in entries {
                    self.name(name);
                    self.value(value);
                }
                self.close('}');
            }
        }
    }

    fn quoted(&mut self, text: &str) {
        self.out.push('"');
        let mut copied = 0;
        for (at, letter) in text.char_indices() {
            let special = match letter {
                '"' | '\\' | '\0'..='\u{1f}' => true,
                '\u{85}' | '\u{2028}' | '\u{2029}' => true,
                '\u{7f}'..='\u{9f}' => self.dialect == Dialect::SystemText,
                _ => false,
            };
            if !special {
                continue;
            }
            self.out.push_str(&text[copied..at]);
            copied = at + letter.len_utf8();
            match letter {
                '"' => self.out.push_str("\\\""),
                '\\' => self.out.push_str("\\\\"),
                '\n' => self.out.push_str("\\n"),
                '\r' => self.out.push_str("\\r"),
                '\t' => self.out.push_str("\\t"),
                '\u{8}' => self.out.push_str("\\b"),
                '\u{c}' => self.out.push_str("\\f"),
                other if self.dialect == Dialect::SystemText => {
                    let _ = write!(self.out, "\\u{:04X}", other as u32);
                }
                other => {
                    let _ = write!(self.out, "\\u{:04x}", other as u32);
                }
            }
        }
        self.out.push_str(&text[copied..]);
        self.out.push('"');
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn order_and_escapes_survive_a_round_trip() {
        let text = r#"{"b":1,"a":["x\\y","\u0001\"",true,null],"в":{},"c":[]}"#;
        let value = Value::parse(text).unwrap();
        let mut writer = Writer::compact();
        writer.value(&value);
        assert_eq!(writer.out, text);
        assert_eq!(value.get("a").unwrap().items()[0].as_str(), Some("x\\y"));
    }

    #[test]
    fn pretty_text_matches_newtonsoft() {
        let value = Value::parse(r#"{"a":[1,"x"],"b":{},"c":[],"d":{"e":true}}"#).unwrap();
        let mut writer = Writer::pretty(Dialect::Newtonsoft);
        writer.value(&value);
        let expected = "{\n  \"a\": [\n    1,\n    \"x\"\n  ],\n  \"b\": {},\n  \"c\": [],\n  \"d\": {\n    \"e\": true\n  }\n}";
        assert_eq!(writer.out.replace("\r\n", "\n"), expected);
    }

    #[test]
    fn comments_and_trailing_commas_are_accepted() {
        assert!(Value::parse("// a\n{ \"a\": [1, 2,], /* b */ }").is_ok());
        assert!(Value::parse("{\"a\": 1} x").is_err());
        assert!(Value::parse("{\"a\" 1}").is_err());
        assert!(Value::parse(&"[".repeat(100_000)).is_err());
    }
}
