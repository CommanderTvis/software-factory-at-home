//! Подписи пакетов: принимает только безупречные.
//!
//! NuGet различает десятки изъянов: одни терпит, о других предупреждает, третьи отвергает. Здесь один ответ на любой изъян:
//! пакет не ставится, а восстановление отдаётся штатному restore, и решает он.

use aws_lc_rs::digest::{self, Algorithm};
use aws_lc_rs::signature::{self, UnparsedPublicKey, VerificationAlgorithm};
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::{Arc, Mutex, OnceLock};

// ---- DER ----

#[derive(Clone, Copy, Debug)]
struct Node<'a> {
    tag: u8,
    body: &'a [u8],
    /// Вместе с тегом и длиной.
    whole: &'a [u8],
}

const BROKEN: &str = "cannot parse signature";
const SEQUENCE: u8 = 0x30;
const SET: u8 = 0x31;
const INTEGER: u8 = 0x02;
const BIT_STRING: u8 = 0x03;
const OCTET_STRING: u8 = 0x04;
const OID: u8 = 0x06;

fn split(input: &[u8]) -> Result<(Node<'_>, &[u8]), String> {
    split_within(input, 16)
}

fn split_within(input: &[u8], depth: u8) -> Result<(Node<'_>, &[u8]), String> {
    let (&tag, rest) = input.split_first().ok_or(BROKEN)?;
    let (&first, mut rest) = rest.split_first().ok_or(BROKEN)?;
    // Длинные теги в подписях NuGet не встречаются.
    if tag & 0x1f == 0x1f {
        return Err(BROKEN.to_string());
    }
    if first == 0x80 {
        return unbounded(input, rest, depth);
    }
    let mut length = usize::from(first);
    if first > 0x80 {
        let count = usize::from(first & 0x7f);
        if count > 4 || rest.len() < count {
            return Err(BROKEN.to_string());
        }
        let (bytes, tail) = rest.split_at(count);
        length = bytes
            .iter()
            .fold(0, |sum, byte| sum << 8 | usize::from(*byte));
        rest = tail;
    }
    if rest.len() < length {
        return Err(BROKEN.to_string());
    }
    let (body, tail) = rest.split_at(length);
    let whole = &input[..input.len() - tail.len()];
    Ok((Node { tag, body, whole }, tail))
}

/// Неопределённая длина (BER): так пишут старые службы меток времени. Конец — два нулевых байта.
fn unbounded<'a>(
    input: &'a [u8],
    body: &'a [u8],
    depth: u8,
) -> Result<(Node<'a>, &'a [u8]), String> {
    let tag = input[0];
    if tag & 0x20 == 0 || depth == 0 {
        return Err(BROKEN.to_string());
    }
    let mut rest = body;
    let tail = loop {
        match rest.strip_prefix(&[0, 0]) {
            Some(tail) => break tail,
            None => rest = split_within(rest, depth - 1)?.1,
        }
    };
    let body = &body[..body.len() - rest.len()];
    let whole = &input[..input.len() - tail.len()];
    Ok((Node { tag, body, whole }, tail))
}

impl<'a> Node<'a> {
    fn parse(input: &'a [u8]) -> Result<Self, String> {
        match split(input)? {
            (node, []) => Ok(node),
            _ => Err(BROKEN.to_string()),
        }
    }

    /// Содержимое OCTET STRING, в BER — из единственного куска.
    fn octets(self) -> Result<&'a [u8], String> {
        if self.tag == OCTET_STRING | 0x20 {
            return match self.children()?[..] {
                [chunk] => Ok(chunk.of(OCTET_STRING)?.body),
                _ => Err(BROKEN.to_string()),
            };
        }
        Ok(self.of(OCTET_STRING)?.body)
    }

    fn children(self) -> Result<Vec<Node<'a>>, String> {
        let mut nodes = Vec::new();
        let mut rest = self.body;
        while !rest.is_empty() {
            let (node, tail) = split(rest)?;
            nodes.push(node);
            rest = tail;
        }
        Ok(nodes)
    }

    fn of(self, tag: u8) -> Result<Self, String> {
        if self.tag == tag {
            Ok(self)
        } else {
            Err(BROKEN.to_string())
        }
    }

    /// Время UTCTime или GeneralizedTime в миллисекундах от начала эпохи.
    fn time(self) -> Result<i64, String> {
        let text = std::str::from_utf8(self.body).map_err(|_| BROKEN)?;
        let text = text.strip_suffix('Z').ok_or(BROKEN)?;
        let (year, rest) = match self.tag {
            0x17 if text.len() == 12 => {
                let year: i64 = text[..2].parse().map_err(|_| BROKEN)?;
                (
                    if year < 50 { 2000 + year } else { 1900 + year },
                    &text[2..],
                )
            }
            0x18 if text.len() >= 14 && text.is_ascii() => {
                (text[..4].parse().map_err(|_| BROKEN)?, &text[4..])
            }
            _ => return Err(BROKEN.to_string()),
        };
        let (digits, fraction) = rest.split_once('.').unwrap_or((rest, ""));
        if digits.len() != 10
            || !digits
                .bytes()
                .chain(fraction.bytes())
                .all(|it| it.is_ascii_digit())
        {
            return Err(BROKEN.to_string());
        }
        let part = |at: usize| digits[at..at + 2].parse::<i64>().unwrap_or(0);
        let (month, day) = (part(0), part(2));
        // Дни от 1970-01-01: год начинается с марта, чтобы високосный день был последним.
        let shifted = if month <= 2 { year - 1 } else { year };
        let day_of_year = (153 * (month + if month > 2 { -3 } else { 9 }) + 2) / 5 + day - 1;
        let days =
            shifted * 365 + shifted / 4 - shifted / 100 + shifted / 400 + day_of_year - 719_468;
        let seconds = days * 86_400 + part(4) * 3600 + part(6) * 60 + part(8);
        let millis: i64 = format!("{fraction:0<3}")[..3].parse().unwrap_or(0);
        Ok(seconds * 1000 + millis)
    }
}

/// Запись OID точками, чтобы сравнивать с документацией.
fn oid(node: Node) -> Result<String, String> {
    let body = node.of(OID)?.body;
    let mut parts: Vec<u64> = Vec::new();
    let mut value: u64 = 0;
    for byte in body {
        value = value.checked_mul(128).ok_or(BROKEN)? | u64::from(byte & 0x7f);
        if byte & 0x80 == 0 {
            if parts.is_empty() {
                let first = (value / 40).min(2);
                parts.push(first);
                value -= first * 40;
            }
            parts.push(value);
            value = 0;
        }
    }
    let parts: Vec<String> = parts.iter().map(u64::to_string).collect();
    Ok(parts.join("."))
}

// ---- Алгоритмы ----

fn hash(name: &str) -> Result<&'static Algorithm, String> {
    match name {
        "2.16.840.1.101.3.4.2.1" => Ok(&digest::SHA256),
        "2.16.840.1.101.3.4.2.2" => Ok(&digest::SHA384),
        "2.16.840.1.101.3.4.2.3" => Ok(&digest::SHA512),
        _ => Err(format!("signature uses hash {name}")),
    }
}

/// Как проверить подпись: `kind` — алгоритм подписи, `hashed` — хэш, если алгоритм его не называет.
fn verifier(
    kind: &str,
    hashed: &str,
    key: &Certificate,
) -> Result<&'static dyn VerificationAlgorithm, String> {
    const SHA256: &str = "2.16.840.1.101.3.4.2.1";
    const SHA384: &str = "2.16.840.1.101.3.4.2.2";
    const SHA512: &str = "2.16.840.1.101.3.4.2.3";
    let hashed = match kind {
        "1.2.840.113549.1.1.1" => hashed,
        "1.2.840.113549.1.1.11" | "1.2.840.10045.4.3.2" => SHA256,
        "1.2.840.113549.1.1.12" | "1.2.840.10045.4.3.3" => SHA384,
        "1.2.840.113549.1.1.13" => SHA512,
        _ => return Err(format!("signature uses algorithm {kind}")),
    };
    let is_rsa = kind.starts_with("1.2.840.113549.1.1.");
    match (key.algorithm.as_str(), hashed) {
        ("1.2.840.113549.1.1.1", SHA256) if is_rsa => Ok(&signature::RSA_PKCS1_2048_8192_SHA256),
        ("1.2.840.113549.1.1.1", SHA384) if is_rsa => Ok(&signature::RSA_PKCS1_2048_8192_SHA384),
        ("1.2.840.113549.1.1.1", SHA512) if is_rsa => Ok(&signature::RSA_PKCS1_2048_8192_SHA512),
        ("1.2.840.10045.3.1.7", SHA256) if !is_rsa => Ok(&signature::ECDSA_P256_SHA256_ASN1),
        ("1.3.132.0.34", SHA384) if !is_rsa => Ok(&signature::ECDSA_P384_SHA384_ASN1),
        ("1.3.132.0.34", SHA256) if !is_rsa => Ok(&signature::ECDSA_P384_SHA256_ASN1),
        _ => Err(format!("signature {kind} with key {}", key.algorithm)),
    }
}

fn verify(
    kind: &str,
    hashed: &str,
    key: &Certificate,
    message: &[u8],
    signature: &[u8],
) -> Result<(), String> {
    let algorithm = verifier(kind, hashed, key)?;
    UnparsedPublicKey::new(algorithm, &key.key)
        .verify(message, signature)
        .map_err(|_| "signature verification failed".to_string())
}

// ---- Сертификаты ----

#[derive(Clone, Debug)]
struct Certificate {
    whole: Vec<u8>,
    signed: Vec<u8>,
    kind: String,
    signature: Vec<u8>,
    serial: Vec<u8>,
    issuer: Vec<u8>,
    subject: Vec<u8>,
    not_before: i64,
    not_after: i64,
    /// OID ключа: для RSA — алгоритм, для эллиптических — кривая.
    algorithm: String,
    key: Vec<u8>,
    key_id: Vec<u8>,
    is_authority: bool,
    max_path: Option<u64>,
    /// Биты keyUsage, если расширение есть.
    usage: Option<u8>,
    purposes: Option<Vec<String>>,
    /// Адреса списков отзыва.
    lists: Vec<String>,
}

const CODE_SIGNING: &str = "1.3.6.1.5.5.7.3.3";
const TIME_STAMPING: &str = "1.3.6.1.5.5.7.3.8";
const LIFETIME_SIGNING: &str = "1.3.6.1.4.1.311.10.3.13";

impl Certificate {
    fn parse(node: Node) -> Result<Self, String> {
        let parts = node.of(SEQUENCE)?.children()?;
        let [signed, kind, value] = parts[..] else {
            return Err(BROKEN.to_string());
        };
        let mut fields = signed.of(SEQUENCE)?.children()?.into_iter().peekable();
        fields.next_if(|it| it.tag == 0xa0);
        let mut next = || fields.next().ok_or(BROKEN);
        let serial = next()?.of(INTEGER)?;
        let inner = next()?;
        if inner.whole != kind.whole {
            return Err(BROKEN.to_string());
        }
        let issuer = next()?;
        let validity = next()?.of(SEQUENCE)?.children()?;
        let subject = next()?;
        let info = next()?.of(SEQUENCE)?.children()?;
        let (&[not_before, not_after], &[algorithm, key]) = (&validity[..], &info[..]) else {
            return Err(BROKEN.to_string());
        };
        let algorithms = algorithm.of(SEQUENCE)?.children()?;
        let mut name = oid(*algorithms.first().ok_or(BROKEN)?)?;
        if name == "1.2.840.10045.2.1" {
            name = oid(*algorithms.get(1).ok_or(BROKEN)?)?;
        }
        let mut certificate = Self {
            whole: node.whole.to_vec(),
            signed: signed.whole.to_vec(),
            kind: oid(*kind.of(SEQUENCE)?.children()?.first().ok_or(BROKEN)?)?,
            signature: bits(value)?.to_vec(),
            serial: serial.body.to_vec(),
            issuer: issuer.whole.to_vec(),
            subject: subject.whole.to_vec(),
            not_before: not_before.time()?,
            not_after: not_after.time()?,
            algorithm: name,
            key: bits(key)?.to_vec(),
            key_id: Vec::new(),
            is_authority: false,
            max_path: None,
            usage: None,
            purposes: None,
            lists: Vec::new(),
        };
        for field in fields.filter(|it| it.tag == 0xa3) {
            let list = Node::parse(field.body)?.of(SEQUENCE)?;
            for extension in list.children()? {
                certificate.extend(extension)?;
            }
        }
        Ok(certificate)
    }

    fn extend(&mut self, extension: Node) -> Result<(), String> {
        let parts = extension.of(SEQUENCE)?.children()?;
        let name = oid(*parts.first().ok_or(BROKEN)?)?;
        let is_critical = parts
            .get(1)
            .is_some_and(|it| it.tag == 0x01 && it.body != [0]);
        let value = parts.last().ok_or(BROKEN)?.of(OCTET_STRING)?.body;
        match name.as_str() {
            "2.5.29.19" => {
                for part in Node::parse(value)?.of(SEQUENCE)?.children()? {
                    match part.tag {
                        0x01 => self.is_authority = part.body != [0],
                        INTEGER => {
                            let bytes = part.body.iter();
                            self.max_path =
                                Some(bytes.fold(0, |sum: u64, byte| sum << 8 | u64::from(*byte)));
                        }
                        _ => return Err(BROKEN.to_string()),
                    }
                }
            }
            "2.5.29.15" => self.usage = Some(*bits(Node::parse(value)?)?.first().unwrap_or(&0)),
            "2.5.29.37" => {
                let purposes = Node::parse(value)?.of(SEQUENCE)?.children()?;
                self.purposes = Some(purposes.into_iter().map(oid).collect::<Result<_, _>>()?);
            }
            "2.5.29.31" => {
                for point in Node::parse(value)?.of(SEQUENCE)?.children()? {
                    // DistributionPoint [0] → fullName [0] → uniformResourceIdentifier [6].
                    let names = point.of(SEQUENCE)?.children()?.into_iter();
                    for name in names.filter(|it| it.tag == 0xa0) {
                        let full = name.children()?.into_iter().filter(|it| it.tag == 0xa0);
                        for address in full.map(Node::children) {
                            let addresses = address?.into_iter().filter(|it| it.tag == 0x86);
                            let addresses = addresses
                                .filter_map(|it| std::str::from_utf8(it.body).ok())
                                .filter(|it| it.starts_with("http://"));
                            self.lists.extend(addresses.map(str::to_string));
                        }
                    }
                }
            }
            "2.5.29.14" => self.key_id = Node::parse(value)?.of(OCTET_STRING)?.body.to_vec(),
            // Ограничения имён нужно исполнять, а не пропускать.
            "2.5.29.30" => return Err("certificate has name constraints".to_string()),
            // Политики: NuGet их не требует.
            "2.5.29.32" => {}
            _ if is_critical => return Err(format!("certificate has critical extension {name}")),
            _ => {}
        }
        Ok(())
    }

    fn has_purpose(&self, purpose: &str) -> bool {
        self.purposes
            .as_ref()
            .is_some_and(|purposes| purposes.iter().any(|it| it == purpose))
    }

    fn fingerprint(&self) -> String {
        hex(digest::digest(&digest::SHA256, &self.whole).as_ref())
    }

    fn hashed(&self, algorithm: &str) -> Option<String> {
        let algorithm = match algorithm {
            "SHA256" => &digest::SHA256,
            "SHA384" => &digest::SHA384,
            "SHA512" => &digest::SHA512,
            _ => return None,
        };
        Some(hex(digest::digest(algorithm, &self.whole).as_ref()))
    }
}

fn bits(node: Node<'_>) -> Result<&[u8], String> {
    match node.of(BIT_STRING)?.body.split_first() {
        // Число неиспользуемых битов важно только для keyUsage, а там лишние биты нулевые.
        Some((unused, rest)) if *unused < 8 => Ok(rest),
        _ => Err(BROKEN.to_string()),
    }
}

fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|byte| format!("{byte:02x}")).collect()
}

/// Корневые сертификаты по имени владельца.
#[derive(Debug, Default)]
struct Roots(HashMap<Vec<u8>, Vec<Certificate>>);

impl Roots {
    fn read(path: &Path) -> Result<Self, String> {
        let text = std::fs::read_to_string(path);
        let text = text.map_err(|error| format!("{}: {error}", path.display()))?;
        let mut roots = Self::default();
        for part in text.split("-----BEGIN CERTIFICATE-----").skip(1) {
            let body = part.split("-----END").next().unwrap_or_default();
            let bytes = unbase64(body).ok_or_else(|| format!("{}: not PEM", path.display()))?;
            // Корень, который не разобрать, просто никого не удостоверит.
            if let Ok(root) = Node::parse(&bytes).and_then(Certificate::parse) {
                roots.0.entry(root.subject.clone()).or_default().push(root);
            }
        }
        Ok(roots)
    }

    /// Цепочка от сертификата до доверенного корня.
    fn check(
        &self,
        leaf: &Certificate,
        others: &[Certificate],
        purpose: &str,
        revocation: &Revocation,
    ) -> Result<(), String> {
        if !leaf.has_purpose(purpose) || leaf.usage.is_some_and(|usage| usage & 0x80 == 0) {
            return Err("certificate is not valid for this signature".to_string());
        }
        let mut current = leaf;
        for depth in 0..6 {
            let is_signed_by = |parent: &&Certificate| {
                parent.subject == current.issuer
                    && verify(
                        &current.kind,
                        "",
                        parent,
                        &current.signed,
                        &current.signature,
                    )
                    .is_ok()
            };
            // Корень доверен целиком: его собственную подпись не проверяет и .NET.
            let is_root = |root: &Certificate| root.whole == current.whole;
            let known = self.0.get(&current.subject);
            if known.is_some_and(|roots| roots.iter().any(is_root)) {
                return Ok(());
            }
            let mut roots = self.0.get(&current.issuer).into_iter().flatten();
            if let Some(root) = roots.find(is_signed_by) {
                return revocation.check(current, root);
            }
            let parent = others
                .iter()
                .filter(|it| it.whole != current.whole)
                .find(is_signed_by);
            let parent = parent.ok_or("certificate chains to an unknown root")?;
            let allows = |purposes: &Vec<String>| {
                purposes
                    .iter()
                    .any(|it| it == purpose || it == "2.5.29.37.0")
            };
            if !parent.is_authority
                || parent.usage.is_some_and(|usage| usage & 0x04 == 0)
                || parent.max_path.is_some_and(|max| max < depth)
                || !parent.purposes.as_ref().is_none_or(allows)
            {
                return Err("intermediate certificate cannot issue certificates".to_string());
            }
            revocation.check(current, parent)?;
            current = parent;
        }
        Err("certificate chain is too long".to_string())
    }
}

/// Список отозванных сертификатов одного издателя (CRL).
pub struct List {
    issuer: Vec<u8>,
    signed: Vec<u8>,
    kind: String,
    signature: Vec<u8>,
    until: i64,
    serials: HashSet<Vec<u8>>,
}

impl List {
    pub fn parse(bytes: &[u8]) -> Result<Self, String> {
        let parts = Node::parse(bytes)?.of(SEQUENCE)?.children()?;
        let [signed, kind, value] = parts[..] else {
            return Err(BROKEN.to_string());
        };
        let mut fields = signed.of(SEQUENCE)?.children()?.into_iter().peekable();
        fields.next_if(|it| it.tag == INTEGER);
        let mut next = || fields.next().ok_or(BROKEN);
        if next()?.whole != kind.whole {
            return Err(BROKEN.to_string());
        }
        let issuer = next()?.whole.to_vec();
        next()?.time()?;
        // Без срока годности список нельзя хранить; у настоящих издателей срок есть всегда.
        let until = next()?.time()?;
        let mut serials = HashSet::new();
        for entry in fields.next_if(|it| it.tag == SEQUENCE).into_iter() {
            for entry in entry.children()? {
                let fields = entry.of(SEQUENCE)?.children()?;
                let serial = fields.first().ok_or(BROKEN)?.of(INTEGER)?;
                serials.insert(serial.body.to_vec());
            }
        }
        Ok(Self {
            issuer,
            signed: signed.whole.to_vec(),
            kind: oid(*kind.of(SEQUENCE)?.children()?.first().ok_or(BROKEN)?)?,
            signature: bits(value)?.to_vec(),
            until,
            serials,
        })
    }

    pub fn is_current(&self) -> bool {
        now().is_ok_and(|now| now < self.until)
    }
}

fn now() -> Result<i64, String> {
    let since = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH);
    Ok(since.map_err(|_| "system clock is behind")?.as_millis() as i64)
}

type Fetch = Box<dyn Fn(&str) -> Option<List> + Send + Sync>;

/// Отозван ли сертификат. Недоступный список NuGet прощает, если nuget.config не требует подписей.
pub struct Revocation {
    fetch: Fetch,
    known: Mutex<HashMap<String, Arc<OnceLock<Option<List>>>>>,
    is_required: bool,
}

impl Revocation {
    fn check(&self, certificate: &Certificate, parent: &Certificate) -> Result<(), String> {
        for url in &certificate.lists {
            let slot = self
                .known
                .lock()
                .unwrap()
                .entry(url.clone())
                .or_default()
                .clone();
            let list = slot.get_or_init(|| (self.fetch)(url));
            let list = list.as_ref().filter(|it| {
                it.is_current()
                    && it.issuer == parent.subject
                    && verify(&it.kind, "", parent, &it.signed, &it.signature).is_ok()
            });
            if let Some(list) = list {
                return match list.serials.contains(&certificate.serial) {
                    true => Err("certificate is revoked".to_string()),
                    false => Ok(()),
                };
            }
        }
        match self.is_required {
            true => Err("could not check certificate revocation".to_string()),
            false => Ok(()),
        }
    }
}

/// Сертификат, которому доверяет `trustedSigners` из nuget.config.
#[derive(Clone, Debug, PartialEq)]
pub struct Trusted {
    /// `SHA256`, `SHA384` или `SHA512`.
    pub algorithm: String,
    /// Отпечаток строчными буквами.
    pub fingerprint: String,
    /// Автор пакета или источник.
    pub is_author: bool,
    /// Владельцы пакета, которым доверяют на этом источнике; пусто — всем.
    pub owners: Vec<String>,
}

/// Правила подписей из nuget.config.
#[derive(Clone, Debug, Default)]
pub struct Policy {
    /// `signatureValidationMode` = `require`.
    pub is_required: bool,
    pub trusted: Vec<Trusted>,
    /// Почему эти правила движок исполнить не может.
    pub refused: Option<String>,
}

impl Policy {
    /// Подходит ли пакет, подписанный этими сертификатами (`AllowListVerificationProvider`).
    fn check(&self, signed: &[(Author, Certificate, Vec<String>)]) -> Result<(), String> {
        if self.trusted.is_empty() {
            return match self.is_required {
                true => {
                    Err("NU3034: signatures are required, but trustedSigners is empty".to_string())
                }
                false => Ok(()),
            };
        }
        let is_trusted = self.trusted.iter().any(|it| {
            signed.iter().any(|(author, certificate, owners)| {
                it.is_author == (*author == Author::Author)
                    && certificate.hashed(&it.algorithm).as_ref() == Some(&it.fingerprint)
                    && (it.owners.is_empty() || it.owners.iter().any(|it| owners.contains(it)))
            })
        });
        match is_trusted {
            true => Ok(()),
            false => Err("NU3034: signer is not in trustedSigners".to_string()),
        }
    }
}

/// Владельцы пакета, записанные источником в подпись.
fn owners(list: &[(String, Vec<Node>)]) -> Result<Vec<String>, String> {
    let Some([value]) = attribute(list, "1.3.6.1.4.1.311.84.2.1.1.2") else {
        return Ok(Vec::new());
    };
    let names = value.of(SEQUENCE)?.children()?.into_iter();
    let names = names.map(|it| std::str::from_utf8(it.body).map(str::to_string));
    names
        .collect::<Result<_, _>>()
        .map_err(|_| BROKEN.to_string())
}

fn unbase64(text: &str) -> Option<Vec<u8>> {
    let mut out = Vec::with_capacity(text.len() / 4 * 3);
    let (mut buffer, mut count) = (0_u32, 0);
    for byte in text
        .bytes()
        .filter(|byte| !byte.is_ascii_whitespace() && *byte != b'=')
    {
        let value = match byte {
            b'A'..=b'Z' => byte - b'A',
            b'a'..=b'z' => byte - b'a' + 26,
            b'0'..=b'9' => byte - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            _ => return None,
        };
        buffer = buffer << 6 | u32::from(value);
        count += 1;
        if count == 4 {
            out.extend_from_slice(&buffer.to_be_bytes()[1..]);
            (buffer, count) = (0, 0);
        }
    }
    match count {
        0 => {}
        2 => out.push((buffer >> 4) as u8),
        3 => out.extend_from_slice(&((buffer >> 2) as u16).to_be_bytes()),
        _ => return None,
    }
    Some(out)
}

// ---- CMS ----

struct Signer<'a> {
    certificate: Certificate,
    attributes: Vec<(String, Vec<Node<'a>>)>,
    unsigned: Vec<(String, Vec<Node<'a>>)>,
    signature: &'a [u8],
}

struct Message<'a> {
    kind: String,
    content: &'a [u8],
    certificates: Vec<Certificate>,
    signers: Vec<Node<'a>>,
}

fn attributes(node: Node<'_>) -> Result<Vec<(String, Vec<Node<'_>>)>, String> {
    let mut found = Vec::new();
    for attribute in node.children()? {
        let parts = attribute.of(SEQUENCE)?.children()?;
        let [name, values] = parts[..] else {
            return Err(BROKEN.to_string());
        };
        found.push((oid(name)?, values.of(SET)?.children()?));
    }
    Ok(found)
}

fn attribute<'b, 'a>(list: &'b [(String, Vec<Node<'a>>)], name: &str) -> Option<&'b [Node<'a>]> {
    let found = list.iter().find(|(other, _)| other == name);
    found.map(|(_, values)| values.as_slice())
}

impl<'a> Message<'a> {
    fn parse(node: Node<'a>) -> Result<Self, String> {
        let parts = node.of(SEQUENCE)?.children()?;
        let [kind, body] = parts[..] else {
            return Err(BROKEN.to_string());
        };
        if oid(kind)? != "1.2.840.113549.1.7.2" || body.tag != 0xa0 {
            return Err(BROKEN.to_string());
        }
        let fields = Node::parse(body.body)?.of(SEQUENCE)?.children()?;
        let content = fields.get(2).ok_or(BROKEN)?.of(SEQUENCE)?.children()?;
        let [kind, wrapped] = content[..] else {
            return Err(BROKEN.to_string());
        };
        let mut certificates = Vec::new();
        for list in fields.iter().filter(|it| it.tag == 0xa0) {
            // Кроме обычных сертификатов там бывают атрибутные, с тегами [0]–[3]: .NET их тоже пропускает.
            let list = list.children()?.into_iter();
            for certificate in list.filter(|it| it.tag == SEQUENCE) {
                certificates.push(Certificate::parse(certificate)?);
            }
        }
        Ok(Self {
            kind: oid(kind)?,
            content: Node::parse(wrapped.body)?.octets()?,
            certificates,
            signers: fields.last().ok_or(BROKEN)?.of(SET)?.children()?,
        })
    }

    /// Проверяет подпись под `content` и возвращает того, кто подписал.
    fn signer(
        &self,
        node: Node<'a>,
        content: &[u8],
        kind: Option<&str>,
    ) -> Result<Signer<'a>, String> {
        let parts = node.of(SEQUENCE)?.children()?;
        let mut parts = parts.into_iter().skip(1);
        let mut next = || parts.next().ok_or(BROKEN);
        let who = next()?;
        let digest = oid(*next()?.of(SEQUENCE)?.children()?.first().ok_or(BROKEN)?)?;
        let signed = next()?;
        if signed.tag != 0xa0 {
            return Err("signature has no signed attributes".to_string());
        }
        let algorithm = oid(*next()?.of(SEQUENCE)?.children()?.first().ok_or(BROKEN)?)?;
        let signature = next()?.of(OCTET_STRING)?.body;
        let unsigned = match parts.next() {
            Some(node) if node.tag == 0xa1 => attributes(node)?,
            Some(_) => return Err(BROKEN.to_string()),
            None => Vec::new(),
        };
        let names = match who.tag {
            SEQUENCE => who.children()?,
            _ => Vec::new(),
        };
        let is_signer = |it: &&Certificate| match names[..] {
            [issuer, serial] => it.issuer == issuer.whole && it.serial == serial.body,
            _ => who.tag == 0x80 && !it.key_id.is_empty() && it.key_id == who.body,
        };
        let certificate = self.certificates.iter().find(is_signer);
        let certificate = certificate.ok_or("signature has no certificate")?.clone();
        let attributes = attributes(signed)?;
        let expected = digest::digest(hash(&digest)?, content);
        match attribute(&attributes, "1.2.840.113549.1.9.4") {
            Some([value]) if value.of(OCTET_STRING)?.body == expected.as_ref() => {}
            _ => return Err("signed content does not match".to_string()),
        }
        if let Some(kind) = kind {
            match attribute(&attributes, "1.2.840.113549.1.9.3") {
                Some([value]) if oid(*value)? == kind => {}
                _ => return Err("signed content has unexpected type".to_string()),
            }
        }
        // Подписывается SET, а в сообщении он записан с тегом [0].
        let mut message = signed.whole.to_vec();
        message[0] = SET;
        verify(&algorithm, &digest, &certificate, &message, signature)?;
        check_reference(&attributes, &certificate)?;
        Ok(Signer {
            certificate,
            attributes,
            unsigned,
            signature,
        })
    }
}

/// Подпись называет хэш своего сертификата, чтобы его нельзя было подменить (ESSCertID).
fn check_reference(list: &[(String, Vec<Node>)], certificate: &Certificate) -> Result<(), String> {
    let second = attribute(list, "1.2.840.113549.1.9.16.2.47");
    let first = attribute(list, "1.2.840.113549.1.9.16.2.12");
    let (values, is_second) = match (second, first) {
        (Some(values), _) => (values, true),
        (None, Some(values)) => (values, false),
        _ => return Err("signature does not identify its certificate".to_string()),
    };
    let [value] = values else {
        return Err(BROKEN.to_string());
    };
    let list = value.of(SEQUENCE)?.children()?;
    let ids = list.first().ok_or(BROKEN)?.of(SEQUENCE)?.children()?;
    let parts = ids.first().ok_or(BROKEN)?.of(SEQUENCE)?.children()?;
    let (algorithm, value) = match parts[..] {
        [kind, value, ..] if is_second && kind.tag == SEQUENCE => {
            let name = oid(*kind.children()?.first().ok_or(BROKEN)?)?;
            (hash(&name)?, value)
        }
        [value, ..] if is_second => (&digest::SHA256, value),
        [value, ..] => (&digest::SHA1_FOR_LEGACY_USE_ONLY, value),
        [] => return Err(BROKEN.to_string()),
    };
    if digest::digest(algorithm, &certificate.whole).as_ref() != value.of(OCTET_STRING)?.body {
        return Err("signature identifies a different certificate".to_string());
    }
    Ok(())
}

#[derive(Clone, Copy, PartialEq)]
enum Author {
    Author,
    Repository,
}

fn author(list: &[(String, Vec<Node>)]) -> Result<Author, String> {
    let mut found = None;
    for value in attribute(list, "1.2.840.113549.1.9.16.2.16").unwrap_or_default() {
        let name = oid(*value.of(SEQUENCE)?.children()?.first().ok_or(BROKEN)?)?;
        let author = match name.as_str() {
            "1.2.840.113549.1.9.16.6.1" => Author::Author,
            "1.2.840.113549.1.9.16.6.2" => Author::Repository,
            _ => continue,
        };
        if found.replace(author).is_some() {
            return Err("signature has two types".to_string());
        }
    }
    found.ok_or_else(|| "signature has unknown type".to_string())
}

/// Кому доверять: корни для подписей и для меток времени.
pub struct Trust {
    code: Roots,
    time: Roots,
    revocation: Revocation,
    policy: Policy,
}

impl Trust {
    /// `folder` — `trustedroots` из SDK, `fetch` достаёт список отзыва по адресу.
    pub fn read(folder: &Path, policy: Policy, fetch: Fetch) -> Result<Self, String> {
        if let Some(reason) = policy.refused {
            return Err(reason);
        }
        // На Fedora и RHEL NuGet берёт корни системы, а не SDK.
        let system = Path::new("/etc/pki/ca-trust/extracted/pem/objsign-ca-bundle.pem");
        let code = match system.exists() {
            true => Roots::read(system)?,
            false => Roots::read(&folder.join("codesignctl.pem"))?,
        };
        Ok(Self {
            code,
            time: Roots::read(&folder.join("timestampctl.pem"))?,
            revocation: Revocation {
                fetch,
                known: Mutex::default(),
                is_required: policy.is_required,
            },
            policy,
        })
    }

    /// Можно ли поставить пакет без подписи.
    pub fn accepts_unsigned(&self) -> bool {
        !self.policy.is_required
    }

    /// Подпись одного лица с меткой времени и цепочкой сертификатов.
    fn check(&self, message: &Message, signer: &Signer, now: i64) -> Result<(), String> {
        let certificate = &signer.certificate;
        if attribute(&signer.attributes, "1.2.840.113549.1.9.5").is_none() {
            return Err("signature has no timestamp".to_string());
        }
        if certificate.has_purpose(LIFETIME_SIGNING) || certificate.not_before > now {
            return Err("invalid certificate".to_string());
        }
        let (from, to) = match attribute(&signer.unsigned, "1.2.840.113549.1.9.16.2.14") {
            Some([token, ..]) => self.timestamp(*token, signer.signature, now)?,
            _ => (now, now),
        };
        if from <= certificate.not_before || to >= certificate.not_after {
            return Err("signed outside certificate validity period".to_string());
        }
        self.code.check(
            certificate,
            &message.certificates,
            CODE_SIGNING,
            &self.revocation,
        )
    }

    /// Метка времени RFC 3161: когда подпись уже точно существовала, с погрешностью.
    fn timestamp(&self, token: Node, signed: &[u8], now: i64) -> Result<(i64, i64), String> {
        const TOKEN: &str = "1.2.840.113549.1.9.16.1.4";
        let message = Message::parse(token)?;
        let [signer] = message.signers[..] else {
            return Err(BROKEN.to_string());
        };
        if message.kind != TOKEN {
            return Err(BROKEN.to_string());
        }
        let signer = message.signer(signer, message.content, Some(TOKEN))?;
        let fields = Node::parse(message.content)?.of(SEQUENCE)?.children()?;
        let [_, policy, imprint, _, time, ref rest @ ..] = fields[..] else {
            return Err(BROKEN.to_string());
        };
        let imprint = imprint.of(SEQUENCE)?.children()?;
        let [algorithm, value] = imprint[..] else {
            return Err(BROKEN.to_string());
        };
        let algorithm = oid(*algorithm.children()?.first().ok_or(BROKEN)?)?;
        if digest::digest(hash(&algorithm)?, signed).as_ref() != value.of(OCTET_STRING)?.body {
            return Err("timestamp belongs to another signature".to_string());
        }
        let time = time.time()?;
        let accuracy = match rest.first().filter(|it| it.tag == SEQUENCE) {
            Some(accuracy) => {
                let mut micros = 0;
                for part in accuracy.children()? {
                    let value = part
                        .body
                        .iter()
                        .fold(0_i64, |sum, byte| sum << 8 | i64::from(*byte));
                    micros += value
                        * match part.tag {
                            INTEGER => 1_000_000,
                            0x80 => 1000,
                            0x81 => 1,
                            _ => return Err(BROKEN.to_string()),
                        };
                }
                (micros + 999) / 1000
            }
            None if oid(policy)? == "0.4.0.2023.1.1" => 1000,
            None => 0,
        };
        let certificate = &signer.certificate;
        if certificate.not_before > now
            || time < certificate.not_before
            || time > certificate.not_after
        {
            return Err("timestamp is outside validity period".to_string());
        }
        let others = &message.certificates;
        self.time
            .check(certificate, others, TIME_STAMPING, &self.revocation)?;
        Ok((time - accuracy, time + accuracy))
    }

    /// Проверяет подпись пакета. `content_hash` считает хэш пакета без файла подписи нужным алгоритмом.
    /// `allowed` — отпечатки сертификатов, которыми обязан подписывать источник.
    pub fn verify(
        &self,
        signature: &[u8],
        allowed: Option<&[String]>,
        content_hash: impl Fn(&'static Algorithm) -> Vec<u8>,
    ) -> Result<(), String> {
        let now = now()?;
        let message = Message::parse(Node::parse(signature)?)?;
        let [signer] = message.signers[..] else {
            return Err("expected a single signature".to_string());
        };
        const DATA: &str = "1.2.840.113549.1.7.1";
        if message.kind != DATA {
            return Err(BROKEN.to_string());
        }
        let primary = message.signer(signer, message.content, Some(DATA))?;
        let content = std::str::from_utf8(message.content).map_err(|_| BROKEN)?;
        let mut lines = content.lines();
        if lines.next() != Some("Version:1") || lines.next() != Some("") {
            return Err("signature has unknown version".to_string());
        }
        let (name, expected) = lines
            .next()
            .and_then(|line| line.split_once(':'))
            .ok_or(BROKEN)?;
        let algorithm = hash(name.strip_suffix("-Hash").ok_or(BROKEN)?)?;
        if unbase64(expected).is_none_or(|expected| expected != content_hash(algorithm)) {
            return Err("package content changed after signing".to_string());
        }
        self.check(&message, &primary, now)?;
        let mut repository = None;
        let kind = author(&primary.attributes)?;
        if kind == Author::Repository {
            repository = Some(primary.certificate.clone());
        }
        let mut signed = vec![(
            kind,
            primary.certificate.clone(),
            owners(&primary.attributes)?,
        )];
        for node in attribute(&primary.unsigned, "1.2.840.113549.1.9.6").unwrap_or_default() {
            let counter = message.signer(*node, primary.signature, None)?;
            if author(&counter.attributes)? == Author::Repository {
                if repository.is_some() {
                    return Err("two repository signatures".to_string());
                }
                self.check(&message, &counter, now)?;
                let owners = owners(&counter.attributes)?;
                signed.push((Author::Repository, counter.certificate.clone(), owners));
                repository = Some(counter.certificate);
            }
        }
        if let Some(allowed) = allowed {
            let fingerprint = repository
                .ok_or("missing repository signature")?
                .fingerprint();
            if !allowed.contains(&fingerprint) {
                return Err("repository signature uses an untrusted certificate".to_string());
            }
        }
        self.policy.check(&signed)
    }
}

/// Проверяет ли подписи сам NuGet на этой машине. `dotnet` включает проверку на Linux, а на macOS — нет.
pub fn is_required() -> bool {
    let value = std::env::var("DOTNET_NUGET_SIGNATURE_VERIFICATION").unwrap_or_default();
    if cfg!(target_os = "linux") {
        !value.eq_ignore_ascii_case("false")
    } else {
        cfg!(windows) || value.eq_ignore_ascii_case("true")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn times_are_read() {
        let time = |tag, body: &str| {
            let mut bytes = vec![tag, body.len() as u8];
            bytes.extend_from_slice(body.as_bytes());
            Node::parse(&bytes).unwrap().time().unwrap()
        };
        assert_eq!(time(0x17, "700101000000Z"), 0);
        assert_eq!(time(0x18, "20240229120000.5Z"), 1_709_208_000_500);
    }

    #[test]
    fn oids_are_read() {
        let node = Node::parse(&[6, 9, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 1, 7, 2]).unwrap();
        assert_eq!(oid(node).unwrap(), "1.2.840.113549.1.7.2");
    }

    #[test]
    fn broken_lengths_do_not_panic() {
        for bytes in [
            &[0x30][..],
            &[0x30, 0x84, 0xff],
            &[0x30, 0x80],
            &[0x30, 5, 1],
        ] {
            assert!(Node::parse(bytes).is_err());
        }
    }

    #[test]
    fn base64_is_read() {
        assert_eq!(
            unbase64("YW55IGNhcm5hbCBwbGVhcw==").unwrap(),
            b"any carnal pleas"
        );
        assert_eq!(
            unbase64("YW55IGNhcm5hbCBwbGVhc3U=").unwrap(),
            b"any carnal pleasu"
        );
    }

    // Корень, два выданных им сертификата и список отзыва со вторым из них; сделаны openssl на сто лет.
    const ROOT: &str = "MIIBkDCCATWgAwIBAgIUCHgnX1coL0s2I/39VzyxpOjAoB8wCgYIKoZIzj0EAwIwFDESMBAGA1UEAwwJVGVzdCByb290MCAXDTI2MTIyNjE2MDE1NVoYDzIxMjYxMjAyMTYwMTU1WjAUMRIwEAYDVQQDDAlUZXN0IHJvb3QwWTATBgcqhkjOPQIBBggqhkjOPQMBBwNCAARQSa9EOw9NF04bHCKs2SVtGB0N23lCZXnbnPALkFE6EGMw0M5OVnsDkHqyYIuE5YzuJDuax8LxPgceDjNOyO9Po2MwYTAdBgNVHQ4EFgQU2u9VAIXCpOu6lwDntnDK9kuZNT4wHwYDVR0jBBgwFoAU2u9VAIXCpOu6lwDntnDK9kuZNT4wDwYDVR0TAQH/BAUwAwEB/zAOBgNVHQ8BAf8EBAMCAQYwCgYIKoZIzj0EAwIDSQAwRgIhAMFQujxqThq+Av5C7794gn9LXI44FiuRSpHFeaQ4INGiAiEA6rcSAbkIhzHVPe3W3vJ1QAfz2FlfAN6zdePAvhNBiho=";
    const GOOD: &str = "MIIBqTCCAU6gAwIBAgICEAEwCgYIKoZIzj0EAwIwFDESMBAGA1UEAwwJVGVzdCByb290MCAXDTI2MTIyNjE2MDE1NVoYDzIxMjYxMjAyMTYwMTU1WjAPMQ0wCwYDVQQDDARnb29kMFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEX2zdWOwgCidFRfZpeU4QdbDkHMiMFRi9p0Lw9AWx3PhRHhxD93Ph5ffH7+A/bAYegnB+4uDnom2XLM3OB1NKPqOBkjCBjzATBgNVHSUEDDAKBggrBgEFBQcDAzAOBgNVHQ8BAf8EBAMCB4AwKAYDVR0fBCEwHzAdoBugGYYXaHR0cDovL2xpc3RzLnRlc3QvYS5jcmwwHQYDVR0OBBYEFGlsL4BNjFaCY7q89FLhb1HiIO+JMB8GA1UdIwQYMBaAFNrvVQCFwqTrupcA57ZwyvZLmTU+MAoGCCqGSM49BAMCA0kAMEYCIQDOvtQFw/TQB8AX+iHnOy4v9094DY9+EuMWAWJNlv27KgIhAIl3X17wpCd5/To8MkESDRMfHws4H43oVPuPHwo+KDMi";
    const BAD: &str = "MIIBpzCCAU2gAwIBAgICEAIwCgYIKoZIzj0EAwIwFDESMBAGA1UEAwwJVGVzdCByb290MCAXDTI2MTIyNjE2MDE1NVoYDzIxMjYxMjAyMTYwMTU1WjAOMQwwCgYDVQQDDANiYWQwWTATBgcqhkjOPQIBBggqhkjOPQMBBwNCAAS2shXjab5VpiJAmSsgeZO0EIwn+lplMosYNOioL0BFwi/PIyWem4Ilh0Hi4z4MMgM5fVyBEG2IuqDY5+h+Pof5o4GSMIGPMBMGA1UdJQQMMAoGCCsGAQUFBwMDMA4GA1UdDwEB/wQEAwIHgDAoBgNVHR8EITAfMB2gG6AZhhdodHRwOi8vbGlzdHMudGVzdC9hLmNybDAdBgNVHQ4EFgQUFAEsjQs1JPPdE8IqL+9Ll0GBR+swHwYDVR0jBBgwFoAU2u9VAIXCpOu6lwDntnDK9kuZNT4wCgYIKoZIzj0EAwIDSAAwRQIhAN7gLQ81UvbB94BWXfyDkZhHVwZAOLuxBw8b3PX9O5V4AiB1gz+DWuyEvoYIfd9crWW9pOBfJVhdOv9WNCCjXeI9xQ==";
    const LIST: &str = "MIHDMGwCAQEwCgYIKoZIzj0EAwIwFDESMBAGA1UEAwwJVGVzdCByb290Fw0yNjEyMjYxNjAxNTVaGA8yMTI2MTIwMjE2MDE1NVowFTATAgIQAhcNMjYxMjI2MTYwMTU1WqAOMAwwCgYDVR0UBAMCAQEwCgYIKoZIzj0EAwIDRwAwRAIgbFojAUjDNNjIacS60iPK8SEm8LoHL8EYKWWJULarL+oCIHcZv9/OdPAaRf09YPcJsX8O8yw91AZ4QN8JSzbK01eg";

    #[test]
    fn revoked_certificate_is_refused() {
        let certificate = |text| {
            let bytes = unbase64(text).unwrap();
            Certificate::parse(Node::parse(&bytes).unwrap()).unwrap()
        };
        let root = certificate(ROOT);
        let roots = Roots(HashMap::from([(root.subject.clone(), vec![root])]));
        let check = |text, list: Option<&'static str>, is_required| {
            let revocation = Revocation {
                fetch: Box::new(move |url| {
                    assert_eq!(url, "http://lists.test/a.crl");
                    List::parse(&unbase64(list?).unwrap()).ok()
                }),
                known: Mutex::default(),
                is_required,
            };
            roots.check(&certificate(text), &[], CODE_SIGNING, &revocation)
        };
        assert_eq!(check(GOOD, Some(LIST), true), Ok(()));
        assert!(check(BAD, Some(LIST), false).is_err());
        // Списка нет: NuGet прощает, только если подписи не обязательны.
        assert_eq!(check(BAD, None, false), Ok(()));
        assert!(check(GOOD, None, true).is_err());
    }

    /// Все подписи пакетов этой машины: штатный restore их уже принял. Запускается вручную:
    /// `SFAH_TRUST=<sdk>/trustedroots cargo test --bin sfah every_installed -- --ignored --nocapture`.
    #[test]
    #[ignore = "нужна заполненная папка пакетов"]
    fn every_installed_signature_is_accepted() {
        let trust = std::env::var_os("SFAH_TRUST").expect("SFAH_TRUST");
        let trust = Trust::read(Path::new(&trust), Policy::default(), Box::new(|_| None)).unwrap();
        let packages = std::env::home_dir().unwrap().join(".nuget/packages");
        let mut files = Vec::new();
        for id in std::fs::read_dir(packages).unwrap().flatten() {
            for version in std::fs::read_dir(id.path()).into_iter().flatten().flatten() {
                files.push(version.path().join(".signature.p7s"));
            }
        }
        let counts = std::sync::Mutex::new(std::collections::BTreeMap::new());
        super::super::engine::parallel(files.len(), 4, |at| {
            let Ok(bytes) = std::fs::read(&files[at]) else {
                return Ok(());
            };
            let message = Message::parse(Node::parse(&bytes)?);
            // Содержимое пакета здесь не проверяется: хэш берётся из самой подписи.
            let expected = message.as_ref().ok().and_then(|it| {
                let text = std::str::from_utf8(it.content).ok()?;
                unbase64(text.lines().nth(2)?.split_once(':')?.1)
            });
            let result = trust.verify(&bytes, None, |_| expected.clone().unwrap_or_default());
            let mut counts = counts.lock().unwrap();
            let entry = counts
                .entry(result.err().unwrap_or_default())
                .or_insert((0, files[at].clone()));
            entry.0 += 1;
            Ok(())
        })
        .unwrap();
        let counts = counts.into_inner().unwrap();
        for (error, (count, file)) in &counts {
            println!("{count} «{error}» {}", file.display());
        }
        assert_eq!(counts.len(), 1, "не все подписи приняты");
    }
}
