//! Aller-retour du codec binaire : les classes et les entrées doivent survivre telles quelles.
use v8::codec::{decode_value, encode_value, V8Value};

fn host(entries: Vec<(&str, V8Value)>) -> V8Value {
    V8Value::class_object(
        "Host",
        entries.into_iter().map(|(k, v)| (k.to_string(), v)).collect(),
    )
}

fn method(id: u64) -> V8Value {
    V8Value::class_object("Method", vec![("id".to_string(), V8Value::Number(id as f64))])
}

fn property(get: u64, set: u64) -> V8Value {
    V8Value::class_object(
        "Property",
        vec![
            ("get".to_string(), V8Value::Number(get as f64)),
            ("set".to_string(), V8Value::Number(set as f64)),
        ],
    )
}

#[test]
fn roundtrip_keeps_entry_classes() {
    let value = host(vec![
        ("version", V8Value::String("1.2.3".to_string())),
        ("counter", property(201, 202)),
        ("ping", method(203)),
        ("fetch", method(204)),
    ]);

    let bytes        = encode_value(&value).unwrap();
    let decoded      = decode_value(&bytes).unwrap();
    let V8Value::Object { entries, .. } = &decoded else {
        panic!("decoded is not an object: {decoded:?}");
    };

    for (index, (key, entry)) in entries.iter().enumerate() {
        let class = match entry {
            V8Value::Object { class, .. } => class.as_str(),
            _ => "<value>",
        };
        assert!(
            !class.is_empty() || key == "version",
            "#{index} {key} a perdu sa classe"
        );
    }

    assert_eq!(decoded, value, "le codec a perdu des informations");
}
