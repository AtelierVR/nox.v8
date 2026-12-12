//! Codec binaire typé pour les valeurs échangées entre Rust/V8 et C#.
//!
//! Objectif : **le moins de tags possible**. Seules les primitives JS (qui n'ont pas
//! d'équivalent) et les deux conteneurs ont un tag. Tout le reste (Date, Error et
//! n'importe quelle classe .NET) passe par `Object` + un nom de classe, ce qui évite
//! d'ajouter un tag par type.
//!
//! Format (petit-boutien, sans alignement imposé) :
//! - `0x00` Undefined, `0x01` Null, `0x02` Bool + 1 octet, `0x03` Number f64 (8 octets),
//! - `0x04` String u32 len + UTF-8, `0x05` BigInt (chaîne décimale), `0x06` Symbol (description),
//! - `0x07` Array u32 count + valeurs,
//! - `0x08` Object : u32 classLen + UTF-8 class, u32 count + [u32 keyLen + UTF-8 key + value].
//!
//! Conventions de classe portées par `Object` :
//! - classe vide → objet simple ;
//! - `"Date"` → `v8::Date` (entrée `time` = millisecondes) ;
//! - `"Error"` → `v8::Exception::Error` (entrées `name`, `message`, `stack`) ;
//! - toute autre classe → objet simple (nom conservé, instanciation best-effort côté JS).

use std::collections::BTreeMap;

pub const TAG_UNDEFINED: u8 = 0x00;
pub const TAG_NULL: u8 = 0x01;
pub const TAG_BOOL: u8 = 0x02;
pub const TAG_NUMBER: u8 = 0x03;
pub const TAG_STRING: u8 = 0x04;
pub const TAG_BIGINT: u8 = 0x05;
pub const TAG_SYMBOL: u8 = 0x06;
pub const TAG_ARRAY: u8 = 0x07;
pub const TAG_OBJECT: u8 = 0x08;
pub const TAG_FUNCTION: u8 = 0x09;

/// Nom de classe réservé pour un `v8::Date` (entrée `time`).
pub const CLASS_DATE: &str = "Date";
/// Nom de classe réservé pour une erreur JS (entrées `name`, `message`, `stack`).
pub const CLASS_ERROR: &str = "Error";
/// Nom de classe réservé pour une Promise JS (entrée `id` = identifiant de résolution).
pub const CLASS_PROMISE: &str = "Promise";
/// Nom de classe réservé pour une instance hôte (objet avec méthodes ClrFunction).
pub const CLASS_HOST: &str = "Host";
/// Nom de classe réservé pour une fonction qui rappelle l'hôte (entrée `id` = hostId).
pub const CLASS_CALLBACK: &str = "Callback";
/// Nom de classe réservé pour une méthode d'objet hôte (entrée `id` = hostId) : posée en fonction JS.
pub const CLASS_METHOD: &str = "Method";
/// Nom de classe réservé pour une propriété d'objet hôte (entrées `get`, `set` = hostIds) : posée en accesseur.
pub const CLASS_PROPERTY: &str = "Property";
/// Clé réservée portant les méthodes d'une instance hôte (Array de [name, hostId]).
pub const HOST_METHODS_KEY: &str = "$methods";
/// Clé réservée portant l'id hôte d'un objet vivant (Proxy : toute propriété passe par l'hôte).
pub const HOST_PROXY_KEY: &str = "$host";

#[derive(Clone, Debug, Default, PartialEq)]
pub enum V8Value {
    #[default]
    Undefined,
    Null,
    Boolean(bool),
    Number(f64),
    String(String),
    /// BigInt JS (`v8::BigInt`, primitif `bigint`), en chaîne décimale signée.
    BigInt(String),
    /// Symbol JS (`v8::Symbol`, primitif `symbol`), description éventuelle.
    Symbol(String),
    Array(Vec<V8Value>),
    /// Objet JS générique. `class` distingue les natifs (`Date`, `Error`, ...) et les classes .NET.
    Object {
        class: String,
        entries: Vec<(String, V8Value)>,
    },
    /// Fonction JS retenue par un handle opaque (registre natif).
    Function(u64),
}

impl V8Value {
    pub fn new_object(entries: Vec<(String, V8Value)>) -> Self {
        Self::Object {
            class: String::new(),
            entries,
        }
    }
    pub fn class_object(class: impl Into<String>, entries: Vec<(String, V8Value)>) -> Self {
        Self::Object {
            class: class.into(),
            entries,
        }
    }
    /// `v8::Date` à partir de millisecondes (depuis l'époque Unix).
    pub fn date(ms: f64) -> Self {
        Self::class_object(CLASS_DATE, vec![("time".to_string(), Self::Number(ms))])
    }
    /// Erreur JS (`v8::Exception::Error`) avec nom/message/pile.
    pub fn error(
        name: impl Into<String>,
        message: impl Into<String>,
        stack: Option<String>,
    ) -> Self {
        let mut entries = vec![
            ("name".to_string(), Self::String(name.into())),
            ("message".to_string(), Self::String(message.into())),
        ];
        if let Some(stack) = stack {
            entries.push(("stack".to_string(), Self::String(stack)));
        }
        Self::class_object(CLASS_ERROR, entries)
    }
    pub fn null() -> Self {
        Self::Null
    }
    pub fn is_undefined(&self) -> bool {
        matches!(self, Self::Undefined)
    }
    pub fn is_null(&self) -> bool {
        matches!(self, Self::Null)
    }
    pub fn as_bool(&self) -> Option<bool> {
        match self {
            Self::Boolean(b) => Some(*b),
            _ => None,
        }
    }
    pub fn as_f64(&self) -> Option<f64> {
        match self {
            Self::Number(n) => Some(*n),
            Self::Boolean(true) => Some(1.0),
            Self::Boolean(false) => Some(0.0),
            _ => None,
        }
    }
    pub fn as_string(&self) -> Option<&str> {
        match self {
            Self::String(s) => Some(s),
            _ => None,
        }
    }
    /// Entrée d'un objet par nom.
    pub fn entry(&self, key: &str) -> Option<&V8Value> {
        match self {
            Self::Object { entries, .. } => entries.iter().find(|(k, _)| k == key).map(|(_, v)| v),
            _ => None,
        }
    }
    pub fn to_object_map(&self) -> BTreeMap<String, V8Value> {
        let mut map = BTreeMap::new();
        if let Self::Object { entries, .. } = self {
            for (k, v) in entries {
                map.insert(k.clone(), v.clone());
            }
        }
        map
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CodecError {
    Truncated { needed: usize, available: usize },
    InvalidTag(u8),
    InvalidUtf8,
    LengthOverflow,
    DepthLimit,
}

impl std::fmt::Display for CodecError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            CodecError::Truncated { needed, available } => {
                write!(
                    f,
                    "truncated buffer: need {} bytes, have {}",
                    needed, available
                )
            }
            CodecError::InvalidTag(t) => write!(f, "invalid value tag 0x{:02x}", t),
            CodecError::InvalidUtf8 => write!(f, "invalid UTF-8 string"),
            CodecError::LengthOverflow => write!(f, "length overflow"),
            CodecError::DepthLimit => write!(f, "nesting depth limit exceeded"),
        }
    }
}

impl std::error::Error for CodecError {}

const MAX_DEPTH: usize = 64;
const MAX_ITEMS: usize = 1_000_000;

pub fn encode(value: &V8Value, out: &mut Vec<u8>) -> Result<(), CodecError> {
    encode_at(value, out, 0)
}

fn encode_at(value: &V8Value, out: &mut Vec<u8>, depth: usize) -> Result<(), CodecError> {
    if depth > MAX_DEPTH {
        return Err(CodecError::DepthLimit);
    }
    match value {
        V8Value::Undefined => out.push(TAG_UNDEFINED),
        V8Value::Null => out.push(TAG_NULL),
        V8Value::Boolean(b) => {
            out.push(TAG_BOOL);
            out.push(if *b { 1 } else { 0 });
        }
        V8Value::Number(n) => {
            out.push(TAG_NUMBER);
            out.extend_from_slice(&n.to_le_bytes());
        }
        V8Value::String(s) => {
            out.push(TAG_STRING);
            write_str(out, s)?;
        }
        V8Value::BigInt(text) => {
            out.push(TAG_BIGINT);
            write_str(out, text)?;
        }
        V8Value::Symbol(description) => {
            out.push(TAG_SYMBOL);
            write_str(out, description)?;
        }
        V8Value::Array(items) => {
            if items.len() > MAX_ITEMS {
                return Err(CodecError::LengthOverflow);
            }
            out.push(TAG_ARRAY);
            write_len(out, items.len())?;
            for item in items {
                encode_at(item, out, depth + 1)?;
            }
        }
        V8Value::Function(handle) => {
            out.push(TAG_FUNCTION);
            out.extend_from_slice(&handle.to_le_bytes());
        }
        V8Value::Object { class, entries } => {
            if entries.len() > MAX_ITEMS {
                return Err(CodecError::LengthOverflow);
            }
            out.push(TAG_OBJECT);
            write_str(out, class)?;
            write_len(out, entries.len())?;
            for (key, val) in entries {
                write_str(out, key)?;
                encode_at(val, out, depth + 1)?;
            }
        }
    }
    Ok(())
}

fn write_len(out: &mut Vec<u8>, len: usize) -> Result<(), CodecError> {
    let len_u32 = u32::try_from(len).map_err(|_| CodecError::LengthOverflow)?;
    out.extend_from_slice(&len_u32.to_le_bytes());
    Ok(())
}

fn write_str(out: &mut Vec<u8>, s: &str) -> Result<(), CodecError> {
    write_len(out, s.len())?;
    out.extend_from_slice(s.as_bytes());
    Ok(())
}

pub struct Decoder<'a> {
    buf: &'a [u8],
    pos: usize,
}

impl<'a> Decoder<'a> {
    pub fn new(buf: &'a [u8]) -> Self {
        Self { buf, pos: 0 }
    }
    pub fn position(&self) -> usize {
        self.pos
    }
    pub fn remaining(&self) -> usize {
        self.buf.len().saturating_sub(self.pos)
    }
    pub fn is_empty(&self) -> bool {
        self.remaining() == 0
    }

    fn read_bytes(&mut self, n: usize) -> Result<&'a [u8], CodecError> {
        if self.remaining() < n {
            return Err(CodecError::Truncated {
                needed: n,
                available: self.remaining(),
            });
        }
        let slice = &self.buf[self.pos..self.pos + n];
        self.pos += n;
        Ok(slice)
    }
    fn read_u8(&mut self) -> Result<u8, CodecError> {
        Ok(self.read_bytes(1)?[0])
    }
    fn read_bool(&mut self) -> Result<bool, CodecError> {
        Ok(self.read_u8()? != 0)
    }
    fn read_u32(&mut self) -> Result<u32, CodecError> {
        let b = self.read_bytes(4)?;
        Ok(u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }
    fn read_f64(&mut self) -> Result<f64, CodecError> {
        let b = self.read_bytes(8)?;
        Ok(f64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }
    fn read_u64(&mut self) -> Result<u64, CodecError> {
        let b = self.read_bytes(8)?;
        Ok(u64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }
    fn read_string(&mut self) -> Result<String, CodecError> {
        let len = self.read_u32()? as usize;
        let bytes = self.read_bytes(len)?;
        std::str::from_utf8(bytes)
            .map(|s| s.to_string())
            .map_err(|_| CodecError::InvalidUtf8)
    }
    fn read_len(&mut self) -> Result<usize, CodecError> {
        let len = self.read_u32()? as usize;
        if len > MAX_ITEMS {
            return Err(CodecError::LengthOverflow);
        }
        Ok(len)
    }

    pub fn decode(&mut self) -> Result<V8Value, CodecError> {
        self.decode_at(0)
    }

    fn decode_at(&mut self, depth: usize) -> Result<V8Value, CodecError> {
        if depth > MAX_DEPTH {
            return Err(CodecError::DepthLimit);
        }
        let tag = self.read_u8()?;
        match tag {
            TAG_UNDEFINED => Ok(V8Value::Undefined),
            TAG_NULL => Ok(V8Value::Null),
            TAG_BOOL => Ok(V8Value::Boolean(self.read_bool()?)),
            TAG_NUMBER => Ok(V8Value::Number(self.read_f64()?)),
            TAG_STRING => Ok(V8Value::String(self.read_string()?)),
            TAG_BIGINT => Ok(V8Value::BigInt(self.read_string()?)),
            TAG_SYMBOL => Ok(V8Value::Symbol(self.read_string()?)),
            TAG_FUNCTION => Ok(V8Value::Function(self.read_u64()?)),
            TAG_ARRAY => {
                let count = self.read_len()?;
                let mut items = Vec::with_capacity(count);
                for _ in 0..count {
                    items.push(self.decode_at(depth + 1)?);
                }
                Ok(V8Value::Array(items))
            }
            TAG_OBJECT => {
                let class = self.read_string()?;
                let count = self.read_len()?;
                let mut entries = Vec::with_capacity(count);
                for _ in 0..count {
                    let key = self.read_string()?;
                    let val = self.decode_at(depth + 1)?;
                    entries.push((key, val));
                }
                Ok(V8Value::Object { class, entries })
            }
            other => Err(CodecError::InvalidTag(other)),
        }
    }
}

pub fn encode_value(value: &V8Value) -> Result<Vec<u8>, CodecError> {
    let mut out = Vec::new();
    encode(value, &mut out)?;
    Ok(out)
}

pub fn decode_value(bytes: &[u8]) -> Result<V8Value, CodecError> {
    let mut dec = Decoder::new(bytes);
    dec.decode()
}

pub fn decode_values(bytes: &[u8]) -> Result<Vec<V8Value>, CodecError> {
    let mut dec = Decoder::new(bytes);
    let mut values = Vec::new();
    while !dec.is_empty() {
        values.push(dec.decode()?);
    }
    Ok(values)
}

pub fn encode_values(values: &[V8Value]) -> Result<Vec<u8>, CodecError> {
    let mut out = Vec::new();
    for value in values {
        encode(value, &mut out)?;
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn round_trip() {
        let value = V8Value::new_object(vec![
            ("name".to_string(), V8Value::String("nox".to_string())),
            ("count".to_string(), V8Value::Number(42.0)),
            (
                "items".to_string(),
                V8Value::Array(vec![V8Value::Boolean(true), V8Value::Null]),
            ),
            (
                "big".to_string(),
                V8Value::BigInt("9007199254740993".to_string()),
            ),
            ("sym".to_string(), V8Value::Symbol("id".to_string())),
            ("when".to_string(), V8Value::date(1_700_000_000_000.0)),
            (
                "err".to_string(),
                V8Value::error("TypeError", "boom", Some("at x".to_string())),
            ),
        ]);
        let encoded = encode_value(&value).unwrap();
        assert_eq!(decode_value(&encoded).unwrap(), value);
    }

    #[test]
    fn truncated_is_error() {
        let encoded = encode_value(&V8Value::String("hello".to_string())).unwrap();
        assert!(decode_value(&encoded[..2]).is_err());
    }
}
