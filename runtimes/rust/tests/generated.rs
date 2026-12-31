//! The conformance corpus over the code nino-gen generates (`tests/generated/nino_types.rs`, from the corpus's
//! .NET types; Nino.Codegen.Tests checks it is what nino-gen writes today): every valid case read and written back
//! byte for byte, every malicious case and every truncated valid case rejected with memory bounded by a small
//! multiple of the input, and mutated cases read without a panic. The JSON comparison is `tests/conformance.rs`'s,
//! over the hand-written codecs; here the bytes written back stand for the value read.
//!
//! The corpus is found at `NINO_CORPUS` or at `tests/conformance/corpus` in the repository. Without one the test passes
//! with a note, unless `NINO_CORPUS_REQUIRED=1`.

#![allow(clippy::unwrap_used)]

#[rustfmt::skip]
#[path = "generated/nino_types.rs"]
mod nino_types;

/// Shapes the corpus does not declare (runtimes/csharp/tests/Nino.Codegen.Tests/Shapes.cs): compiled, and written and read back.
#[rustfmt::skip]
#[path = "generated/shapes.rs"]
mod shapes;

#[path = "common/harness.rs"]
mod harness;

use harness::{allowance, corpus, corpus_or_skip, measured, on_large_stack, read_json, written_back, Rng};

use nino::{NinoRead, NinoWrite};
use nino_types::{with_nino_type, NinoVisit};
use serde_json::Value;

// ---------------------------------------------------------------------------------------------- visitors

struct RoundTrip<'a>(&'a [u8]);

impl NinoVisit<Result<Vec<u8>, nino::Error>> for RoundTrip<'_> {
    fn visit<T: NinoRead + NinoWrite + 'static>(self) -> Result<Vec<u8>, nino::Error> {
        let value: T = nino::deserialize_exact(self.0)?;
        nino::serialize(&value)
    }
}

struct Decode<'a>(&'a [u8]);

impl NinoVisit<Result<(), nino::Error>> for Decode<'_> {
    fn visit<T: NinoRead + NinoWrite + 'static>(self) -> Result<(), nino::Error> {
        nino::deserialize_exact::<T>(self.0).map(drop)
    }
}

// ---------------------------------------------------------------------------------------------- the corpus

/// Optional features the generated code supports.
const SUPPORTED: &[&str] = &["track-references"];

fn optional(case: &Value) -> bool {
    case.get("optional").and_then(Value::as_str).is_some_and(|o| !SUPPORTED.contains(&o))
        || case.get("type").and_then(Value::as_str).is_some_and(|t| NOT_GENERATED.contains(&t))
}

/// The types nino-gen leaves out of Rust (NINOGEN002), with the reason, and their cases skipped.
const NOT_GENERATED: &[&str] = &[
    // Nest<T> holds Nest<List<T>>: a type that needs ever more instantiations, which Rust rejects (E0320).
    "Conformance.NestHolder",
];

fn run() {
    let Some(dir) = corpus_or_skip("generated") else { return };
    let index = read_json(&dir.join("index.json"));
    assert_eq!(index["corpusVersion"], 2, "corpus version");
    let mut failures = Vec::new();
    let (mut passed, mut skipped) = (0, Vec::new());

    for name in index["valid"].as_array().unwrap() {
        let name = name.as_str().unwrap();
        let case = read_json(&dir.join(format!("valid/{name}.json")));
        let ty = case["type"].as_str().unwrap();
        if optional(&case) {
            skipped.push(name.to_string());
            continue;
        }
        let bytes = std::fs::read(dir.join(format!("valid/{name}.bin"))).unwrap();
        let Some(result) = with_nino_type(ty, RoundTrip(&bytes)) else {
            failures.push(format!("{name}: no generated type {ty}"));
            continue;
        };
        match result {
            Err(e) => failures.push(format!("{name}: read or write failed: {e:?}")),
            Ok(written) => {
                if let Some(failure) = written_back(name, &case, &bytes, &written) {
                    failures.push(failure);
                    continue;
                }
                passed += 1;
            }
        }
    }

    for name in index["malicious"].as_array().unwrap() {
        let name = name.as_str().unwrap();
        let case = read_json(&dir.join(format!("malicious/{name}.json")));
        let ty = case["type"].as_str().unwrap();
        if optional(&case) {
            skipped.push(name.to_string());
            continue;
        }
        let bytes = std::fs::read(dir.join(format!("malicious/{name}.bin"))).unwrap();
        let (result, peak) = measured(|| with_nino_type(ty, Decode(&bytes)));
        let Some(result) = result else {
            failures.push(format!("{name}: no generated type {ty}"));
            continue;
        };
        if result.is_ok() && case["expected"] != "error-or-value" {
            failures.push(format!("{name}: accepted ({})", case["exercises"].as_str().unwrap_or("")));
            continue;
        }
        if peak > allowance(bytes.len()) {
            failures.push(format!("{name}: allocated {peak} bytes for {} bytes of input", bytes.len()));
            continue;
        }
        passed += 1;
    }

    let truncations = read_json(&dir.join("malicious/truncations.json"));
    let mut prefixes = 0;
    for entry in truncations["cases"].as_array().unwrap() {
        let name = entry["case"].as_str().unwrap();
        let ty = entry["type"].as_str().unwrap();
        if optional(entry) {
            skipped.push(format!("{name} prefixes"));
            continue;
        }
        let bytes = std::fs::read(dir.join(format!("valid/{name}.bin"))).unwrap();
        for n in 0..bytes.len() {
            let prefix = &bytes[..n];
            let (result, peak) = measured(|| with_nino_type(ty, Decode(prefix)));
            match result {
                None => {
                    failures.push(format!("{name}: no generated type {ty}"));
                    break;
                }
                Some(Ok(())) => {
                    failures.push(format!("{name}: prefix of {n} bytes accepted"));
                    break;
                }
                Some(Err(_)) if peak > allowance(n) => {
                    failures.push(format!("{name}: prefix of {n} bytes allocated {peak} bytes"));
                    break;
                }
                Some(Err(_)) => prefixes += 1,
            }
        }
    }

    eprintln!(
        "generated: {passed} cases and {prefixes} truncated prefixes passed; skipped: {}",
        if skipped.is_empty() { "none".to_string() } else { skipped.join(", ") }
    );
    assert!(failures.is_empty(), "{} failures:\n{}", failures.len(), failures.join("\n"));
}

/// Mutates every valid and malicious case `NINO_FUZZ_ITERATIONS` times (default 100: tests/conformance.rs runs
/// the longer fuzz) as it does (`harness::mutate`): an error or a value, never a panic, and
/// never memory out of proportion to the input.
fn fuzz() {
    let Some(dir) = corpus() else {
        eprintln!("generated fuzz: no corpus (set NINO_CORPUS); skipped");
        return;
    };
    let iterations: usize = std::env::var("NINO_FUZZ_ITERATIONS").ok().and_then(|v| v.parse().ok()).unwrap_or(100);
    let index = read_json(&dir.join("index.json"));
    let mut failures = Vec::new();
    let mut k = 0u64;
    for group in ["valid", "malicious"] {
        for name in index[group].as_array().unwrap() {
            let name = name.as_str().unwrap();
            let case = read_json(&dir.join(format!("{group}/{name}.json")));
            if optional(&case) {
                continue;
            }
            let ty = case["type"].as_str().unwrap();
            let seed = std::fs::read(dir.join(format!("{group}/{name}.bin"))).unwrap();
            k += 1;
            let mut rng = Rng(0x9E37_79B9_7F4A_7C15 ^ k.wrapping_mul(0xD1B5_4A32_D192_ED03));
            for iteration in 0..iterations {
                let mut data = seed.clone();
                harness::mutate(&mut rng, &mut data);
                let outcome = std::panic::catch_unwind(|| measured(|| with_nino_type(ty, Decode(&data))));
                match outcome {
                    Err(_) => failures.push(format!("{name} iteration {iteration}: panicked")),
                    Ok((_, peak)) if peak > allowance(data.len()) => {
                        failures.push(format!("{name} iteration {iteration}: allocated {peak} bytes"))
                    }
                    Ok(_) => {}
                }
            }
        }
    }
    assert!(failures.is_empty(), "{} failures:\n{}", failures.len(), failures.join("\n"));
}

#[test]
fn generated_corpus() {
    on_large_stack(run);
}

#[test]
fn shapes_round_trip() {
    let leaf = shapes::Recursive { value: 2, children: None };
    let holder = shapes::Holder {
        thing: Some(shapes::IThingRef::ThingStruct(Box::new(shapes::ThingStruct { id: 1, extra: -1 }))),
        things: Some(vec![
            None,
            Some(shapes::IThingRef::ThingClass(Box::new(shapes::ThingClass { id: 3, label: Some("x".into()) }))),
        ]),
        tree: shapes::Recursive { value: 1, children: Some(vec![leaf.clone(), leaf]) },
        flags: 1 << 40,
        gaps: Some(vec![shapes::Gappy { small: 7, large: -7 }]),
        names: Some([(1, Some("one".to_string())), (2, None)].into_iter().collect()),
        // A set may hold null, as .NET's HashSet<string> does.
        tags: Some([Some("a".to_string()), None, Some("b".to_string())].into_iter().collect()),
        utf8_tags: Some([None, Some(nino::Utf8("é".into()))].into_iter().collect()),
        pair: (5, None),
        entry: (Some("k".into()), 9),
        maybe: Some(4),
        keywords: Some(Box::new(shapes::Keywords { r#type: 1, self_: 2, r#match: 3, ..Default::default() })),
        ..Default::default()
    };
    let bytes = nino::serialize(&Some(Box::new(holder.clone()))).unwrap();
    let back: Option<Box<shapes::Holder>> = nino::deserialize_exact(&bytes).unwrap();
    assert_eq!(back.as_deref(), Some(&holder));

    let renamed = shapes::Renamed { new_name: 5, other: Some("o".into()) };
    let bytes = nino::serialize(&Some(Box::new(renamed.clone()))).unwrap();
    let back: Option<Box<shapes::Renamed>> = nino::deserialize_exact(&bytes).unwrap();
    assert_eq!(back.as_deref(), Some(&renamed));

    let forest =
        shapes::ForestHolder { forest: Some(vec![Some(shapes::Forest(vec![Some(shapes::Forest::default()), None]))]) };
    let bytes = nino::serialize(&Some(Box::new(forest.clone()))).unwrap();
    let back: Option<Box<shapes::ForestHolder>> = nino::deserialize_exact(&bytes).unwrap();
    assert_eq!(back.as_deref(), Some(&forest));
}

/// A collection of itself counts each level it opens. An empty one and a null open none, but are written and refused
/// where a reader, which counts them before it has their length, reads and refuses them: at the last level and the
/// next, alone and after a sibling as deep.
#[test]
fn self_collections_end_at_the_depth_limit() {
    use shapes::Forest;
    let nested =
        |levels, leaf: &Option<Forest>| (0..levels).fold(leaf.clone(), |inner, _: i32| Some(Forest(vec![inner])));
    for leaf in [Some(Forest::default()), None] {
        for last in [nested(511, &leaf), Some(Forest(vec![nested(510, &leaf), nested(510, &leaf)]))] {
            let bytes = nino::serialize(&last).unwrap();
            assert_eq!(nino::deserialize_exact::<Option<Forest>>(&bytes).unwrap(), last);
            let deeper = [&1i32.to_le_bytes()[..], &bytes].concat();
            let refused = nino::deserialize_exact::<Option<Forest>>(&deeper).unwrap_err();
            assert_eq!(refused.kind(), nino::ErrorKind::TooDeep);
        }
        for next in [nested(512, &leaf), Some(Forest(vec![nested(510, &leaf), nested(511, &leaf)]))] {
            assert_eq!(nino::serialize(&next).unwrap_err().kind(), nino::ErrorKind::TooDeep);
        }
    }
}

/// Generic types: closed uses read and written with the codecs of their arguments.
#[test]
fn generic_shapes_round_trip() {
    use shapes::{Bag, BoxType, Keys, Node, Pair};
    let uses = shapes::Uses {
        number: Some(Box::new(BoxType { value: -42 })),
        text: Some(Box::new(BoxType { value: Some("text".into()) })),
        pair: Pair { key: 1, value: Some("one".into()) },
        nested: Some(Box::new(BoxType { value: Some(Box::new(BoxType { value: 7 })) })),
        mixed: Some(Box::new(BoxType {
            value: Pair { key: Some("g".into()), value: shapes::Gappy { small: 1, large: 2 } },
        })),
        boxes: Some(vec![Some(Box::new(BoxType { value: 1 })), None]),
        bag: Some(Box::new(Bag {
            items: Some(vec![Some(Box::new(BoxType { value: 5 })), None]),
            by_name: Some([("a".to_string(), Some(Box::new(BoxType { value: 6 })))].into_iter().collect()),
            inner: Some(Box::new(BoxType { value: Some(Box::new(BoxType { value: 8 })) })),
            pair: Pair { key: 3, value: None },
            boxes: Some(vec![None]),
            tuple: (4, None),
            ..Default::default()
        })),
        chain: Some(Box::new(Node {
            value: Some("a".into()),
            next: Some(Box::new(Node { value: Some("b".into()), next: None })),
        })),
        array: Some(Box::new(BoxType { value: Some(vec![1, 2]) })),
        tuple: Some(Box::new(BoxType { value: (9, Some("nine".into())) })),
        maybe: Some(Box::new(BoxType { value: Some(7) })),
        entry: Some(Box::new(BoxType { value: (2, Some("two".into())) })),
        set: Some(Box::new(BoxType { value: Some([Some("x".to_string())].into_iter().collect()) })),
        int_keys: Some(Box::new(Keys {
            set: Some([1, 2].into_iter().collect()),
            by_key: Some([(3, 4)].into_iter().collect()),
        })),
        ..Default::default()
    };
    let bytes = nino::serialize(&Some(Box::new(uses.clone()))).unwrap();
    let back: Option<Box<shapes::Uses>> = nino::deserialize_exact(&bytes).unwrap();
    assert_eq!(back.as_deref(), Some(&uses));
}

/// Lists of a generated struct of fixed-size members: one block, the bytes each element writes on its own, and a bad
/// `bool` or a truncation inside any element rejected.
#[test]
fn fixed_size_shapes_as_blocks() {
    use shapes::{Pair, RawPair};
    assert_eq!(<Pair<i64, bool> as NinoRead>::FIXED_SIZE, 9);
    assert_eq!(<RawPair<i32> as NinoWrite>::FIXED_SIZE, 8);
    assert_eq!(<Pair<i32, Option<String>> as NinoRead>::FIXED_SIZE, 0);
    let list: Vec<Pair<i64, bool>> = (0..40).map(|i| Pair { key: i * -977, value: i % 3 == 0 }).collect();
    let bytes = nino::serialize(&list).unwrap();
    let mut each = 40i32.to_le_bytes().to_vec();
    for v in &list {
        each.extend(nino::serialize(v).unwrap());
    }
    assert_eq!(bytes, each);
    assert_eq!(nino::deserialize_exact::<Vec<Pair<i64, bool>>>(&bytes).unwrap(), list);
    for cut in 0..bytes.len() {
        assert!(nino::deserialize::<Vec<Pair<i64, bool>>>(&bytes[..cut]).is_err(), "cut at {cut}");
    }
    for at in [4 + 8, 4 + 9 * 39 + 8] {
        let mut bad = bytes.clone();
        bad[at] = 2;
        assert_eq!(nino::deserialize::<Vec<Pair<i64, bool>>>(&bad).unwrap_err().kind(), nino::ErrorKind::InvalidBool);
    }
    let raw: Vec<RawPair<i32>> = (0..17).map(|i| RawPair { a: i, b: -i }).collect();
    let bytes = nino::serialize(&raw).unwrap();
    assert_eq!(bytes.len(), 4 + 8 * 17);
    assert_eq!(nino::deserialize_exact::<Vec<RawPair<i32>>>(&bytes).unwrap(), raw);
}

/// Fields that always hold so many values, more than `Default` and serde take themselves: the bytes
/// ModelTests.LongFieldsAreTheirValuesOneAfterTheOther (runtimes/csharp/tests/Nino.Codegen.Tests) builds for .NET.
#[test]
fn long_fields_as_dotnet_writes_them() {
    use shapes::{Checklist, Gappy, LongFields};
    let mut value = LongFields { checklists: Some(vec![Checklist::default(); 2]), ..Default::default() };
    let mut expected = vec![1];
    for (i, v) in (0..).zip(&mut value.gaps.item) {
        *v = Gappy { small: i, large: -i32::from(i) };
        expected.extend(u32::from(i).to_le_bytes());
        expected.extend((-i32::from(i)).to_le_bytes());
    }
    for (i, v) in (0..).zip(&mut value.dates.item) {
        let ticks = 638_396_640_000_000_000 + i * 10_000_000;
        *v = nino::DateTime::new(ticks, nino::DateTimeKind::Utc).unwrap();
        expected.extend((ticks | 1 << 62).to_le_bytes());
    }
    for (i, v) in value.checklist.done.iter_mut().enumerate() {
        *v = i % 3 == 0;
        expected.push(u8::from(*v));
    }
    expected.extend(2i32.to_le_bytes());
    for (i, v) in value.checklists.iter_mut().flatten().flat_map(|c| &mut c.done).enumerate() {
        *v = i % 7 == 0;
        expected.push(u8::from(*v));
    }
    assert_eq!(nino::serialize(&Some(Box::new(value.clone()))).unwrap(), expected);
    assert_eq!(nino::deserialize_exact::<Option<Box<LongFields>>>(&expected).unwrap().as_deref(), Some(&value));
    // The last value of each field: a date past DateTime.MaxValue, and bools of 2.
    for (at, b) in [(640, 0x7F), (720, 2), (804, 2), (884, 2)] {
        let mut bad = expected.clone();
        bad[at] = b;
        assert!(nino::deserialize_exact::<Option<Box<LongFields>>>(&bad).is_err(), "byte {at}");
    }
    #[cfg(feature = "serde")]
    assert_eq!(serde_json::from_str::<LongFields>(&serde_json::to_string(&value).unwrap()).unwrap(), value);
}

/// A list of raw `T?` slots.
fn slots<T, const N: usize>(values: [Option<T>; N]) -> Vec<nino::NullableSlot<T>> {
    values.into_iter().map(nino::NullableSlot).collect()
}

/// The bytes .NET writes for Shapes.Strides (a `T?[]` of a raw struct aligned to 4 by the auto layout of the tuple
/// it holds: the flag, three bytes of padding, then the value), as a member and as a type argument.
const STRIDES: &str = "01 02000000 01000000 01000000 02000000 FCFF0300 00000000000000000000000000000000 \
    01 02000000 00000000000000000000000000000000 01000000 01000000 02000000 FCFF0300";

#[test]
fn nullable_strides_as_dotnet_writes_them() {
    use shapes::{BoxType, Strides, TupleCell, TupleInside, ValueTupleByteInt16};
    let cell = TupleCell { a: 1, inside: TupleInside { a: 2, t: ValueTupleByteInt16 { item1: 3, item2: -4 } } };
    let strides = Strides {
        cells: Some(slots([Some(cell), None])),
        boxed: Some(Box::new(BoxType { value: Some(slots([None, Some(cell)])) })),
    };
    let expected: Vec<u8> = STRIDES
        .split_whitespace()
        .flat_map(|w| (0..w.len()).step_by(2).map(move |i| u8::from_str_radix(&w[i..i + 2], 16).unwrap()))
        .collect();
    assert_eq!(nino::serialize(&Some(Box::new(strides.clone()))).unwrap(), expected);
    assert_eq!(nino::deserialize_exact::<Option<Box<Strides>>>(&expected).unwrap(), Some(Box::new(strides)));
}

/// The bytes .NET writes for the NullableSlots of runtimes/csharp/tests/Nino.Codegen.Tests/ModelTests.cs, NullableSlotsHex: a raw
/// `T?` is a slot of a fixed size as the element of every sequence (a queue, a stack, a linked list, a sorted set,
/// a list interface, nested, a set inside type arguments), and a single value in a dictionary and a tuple.
const NULLABLE_SLOTS: &str = "010200000001000000050000000000000000000000020000000000000000000000000000000000000001000000000000000700000000000000 \
    020000000000010903000000000000000000000001000000ffffffff0100000003000000020000000100000001000000000000000000000000 \
    00000000000000000000000000000003000000010000000100000001000000ffffffff00000000010200000001000000040000000000000000 \
    000000010100000002000000000000000000000000000000000000000100000000000000feffffffffffffff02000000010000000002000000 \
    010700000000000000010100000003000000010800000000000000020000000100000000020000000109000000";

/// `Queue<int?> {5, null}`, the two slots of an `int?[]`; `Dictionary<int, long?> {1: null, 2: 7}`, single values.
const QUEUE: &str = "02000000 01000000 05000000 00000000 00000000";
const DICTIONARY: &str = "02000000 01000000 00 02000000 01 0700000000000000";

#[test]
fn nullable_slots_as_dotnet_writes_them() {
    use nino::NullableSlot;
    use shapes::{BoxType, NullableSlots, TupleCell};
    let cell = TupleCell { a: 1, ..Default::default() };
    let value = NullableSlots {
        queue: Some(slots([Some(5), None])),
        stack: Some(slots([None, Some(7)])),
        linked: Some(slots([None, Some(9)])),
        sorted: Some([None, Some(-1), Some(3)].into_iter().map(NullableSlot).collect()),
        read_only: Some(slots([Some(cell), None])),
        nested: Some(vec![Some(slots([Some(1)])), None, Some(slots([]))]),
        boxed_set: Some(Box::new(BoxType { value: Some([Some(4), None].into_iter().map(NullableSlot).collect()) })),
        boxed_nested: Some(Box::new(BoxType {
            value: Some(vec![Some([None, Some(-2)].into_iter().map(NullableSlot).collect())]),
        })),
        map: Some([(1, None), (2, Some(7))].into_iter().collect()),
        boxed_map: Some(Box::new(BoxType { value: Some([(3, Some(8))].into_iter().collect()) })),
        tuples: Some(vec![(1, None), (2, Some(9))]),
    };
    let expected = unhex(NULLABLE_SLOTS);
    assert_eq!(nino::serialize(&Some(Box::new(value.clone()))).unwrap(), expected);
    assert_eq!(
        nino::deserialize_exact::<Option<Box<NullableSlots>>>(&expected).unwrap(),
        Some(Box::new(value.clone()))
    );
    assert_eq!(nino::serialize(&value.queue).unwrap(), unhex(QUEUE));
    assert_eq!(nino::serialize(&value.map).unwrap(), unhex(DICTIONARY));
    assert_eq!(expected[1..21], unhex(QUEUE));
    assert_eq!(expected[215..237], unhex(DICTIONARY));
    // A presence byte other than 0 or 1 is rejected in every sequence: the queue's first slot (at 5), the sorted
    // set's second (at 77), the set's inside a type argument (at 158).
    for at in [5, 77, 158] {
        let mut bad = expected.clone();
        bad[at] = 2;
        let error = nino::deserialize_exact::<Option<Box<NullableSlots>>>(&bad).unwrap_err();
        assert_eq!(error.kind(), nino::ErrorKind::InvalidPresence, "byte {at}");
    }
}

/// The elements of arrays of two and three dimensions are slots too: the bytes .NET writes for the NullableGrids of
/// ModelTests.cs, NullableGridsHex.
const NULLABLE_GRIDS: &str = "010100000002000000010000000500000000000000000000000100000002000000010000000000000000000000000000000000000001000000 \
    00000000070000000000000002000000010000000000000000000000000000000000000001000000010000000000000000000000";

#[test]
fn nullable_grids_as_dotnet_writes_them() {
    use nino::{Grid, NullableSlot};
    use shapes::{NullableGrids, TupleCell};
    let cell = TupleCell { a: 1, ..Default::default() };
    let value = NullableGrids {
        grid: Grid::new([1, 2], vec![NullableSlot(Some(5)), NullableSlot(None)]),
        cube: Grid::new([1, 2, 1], vec![NullableSlot(None), NullableSlot(Some(7))]),
        cells: Grid::new([2, 1], vec![NullableSlot(None), NullableSlot(Some(cell))]),
    };
    let expected = unhex(NULLABLE_GRIDS);
    assert_eq!(nino::serialize(&Some(Box::new(value.clone()))).unwrap(), expected);
    assert_eq!(nino::deserialize_exact::<Option<Box<NullableGrids>>>(&expected).unwrap(), Some(Box::new(value)));
    // The presence byte of the grid's first element (at 9) and of the cube's second (at 53).
    for at in [9, 53] {
        let mut bad = expected.clone();
        bad[at] = 0xff;
        let error = nino::deserialize_exact::<Option<Box<NullableGrids>>>(&bad).unwrap_err();
        assert_eq!(error.kind(), nino::ErrorKind::InvalidPresence, "byte {at}");
    }
}

/// A union's case is written as its type's own formatter writes it: a tuple and a pair item by item, a raw struct as
/// its memory, an array of five dimensions with its lengths. The bytes .NET writes for the AssortedValue of
/// ModelTests.cs, AssortedHex.
#[test]
fn union_cases_as_dotnet_writes_them() {
    use shapes::{Assorted, AssortedHolder, ShapesLeftMark, ShapesLeftSuit, ShapesRightMark, ShapesRightSuit};
    let marks = nino::Grid::new([1; 5], vec![ShapesRightMark { suit: ShapesRightSuit::Hearts, at: 4 }]);
    let value = AssortedHolder {
        items: Some(vec![
            Assorted::ValueTupleByteInt64((1, 2)),
            Assorted::Mark(ShapesLeftMark { row: 3, suit: ShapesLeftSuit::Clubs }),
            Assorted::MarkArray(marks),
            Assorted::KeyValuePairByteSuit((5, ShapesRightSuit::Hearts)),
            Assorted::String(Some("a".into())),
            Assorted::Empty,
        ]),
    };
    let expected = unhex(
        "010600000040dfc3c2010200000000000000df6e10db03017a5eaed10100000001000000010000000100000001000000ffff00000000 \
         000004000000000000009cbef46305ffffcbe911fc036100000000",
    );
    assert_eq!(nino::serialize(&Some(Box::new(value.clone()))).unwrap(), expected);
    assert_eq!(nino::deserialize_exact::<Option<Box<AssortedHolder>>>(&expected).unwrap(), Some(Box::new(value)));
}

fn unhex(text: &str) -> Vec<u8> {
    let text: String = text.split_whitespace().collect();
    (0..text.len()).step_by(2).map(|i| u8::from_str_radix(&text[i..i + 2], 16).unwrap()).collect()
}

/// `NinoNullable<T>` inside a raw struct, its memory there as everywhere: the presence a whole `T` (1 in its first
/// byte), then the value, at 4 for an int and at 16 for a decimal. The bytes .NET writes for the values of
/// runtimes/csharp/tests/Nino.Codegen.Tests/ModelTests.cs (NinoNullableRawHex, NinoNullableRawWideHex).
#[test]
fn nino_nullable_inside_raw_structs_as_dotnet_writes_it() {
    use shapes::{HoldsNinoNullable, HoldsWideNinoNullable, NinoNullableRaw, NinoNullableRawWide};
    let value = NinoNullableRaw {
        one: HoldsNinoNullable { a: 1, b: Some(7).into() },
        many: Some(vec![HoldsNinoNullable { a: 2, b: None.into() }, HoldsNinoNullable { a: 3, b: Some(-1).into() }]),
    };
    let mut expected = unhex("01010000000100000007000000020000000200000000000000000000000300000001000000ffffffff");
    assert_eq!(nino::serialize(&Some(Box::new(value.clone()))).unwrap(), expected);
    assert_eq!(nino::deserialize_exact::<Option<Box<NinoNullableRaw>>>(&expected).unwrap(), Some(Box::new(value)));
    // A presence byte other than 0 or 1 is rejected there too.
    expected[1 + 4] = 2;
    assert!(nino::deserialize_exact::<Option<Box<NinoNullableRaw>>>(&expected).is_err());

    let wide = NinoNullableRawWide {
        one: HoldsWideNinoNullable { a: 1, b: Some(nino::Decimal { flags: 1 << 16, hi: 0, lo: 15 }).into() },
        many: Some(vec![HoldsWideNinoNullable { a: 2, b: None.into() }]),
    };
    let expected = unhex(
        "0101000000000000000100000000000000000000000000000000000100000000000f000000000000000100 \
         000002000000000000000000000000000000000000000000000000000000000000000000000000000000",
    );
    assert_eq!(nino::serialize(&Some(Box::new(wide.clone()))).unwrap(), expected);
    assert_eq!(nino::deserialize_exact::<Option<Box<NinoNullableRawWide>>>(&expected).unwrap(), Some(Box::new(wide)));
    // What .NET's untrusted mode rejects: a byte above the presence's first, and a byte in a value that is absent
    // (One.B's presence at 9, the value of Many[0].B at 45 + 8 + 16).
    for at in [9 + 15, 45 + 8 + 16 + 4] {
        let mut bad = expected.clone();
        bad[at] = 1;
        assert!(nino::deserialize_exact::<Option<Box<NinoNullableRawWide>>>(&bad).is_err(), "byte {at}");
    }
}

/// The bytes .NET writes for the NinoNullableArgs of runtimes/csharp/tests/Nino.Codegen.Tests/ModelTests.cs, NinoNullableArgsHex:
/// `NinoNullable<T>` is its memory wherever it is (a presence and a value of a `T` each), inside type arguments too.
const NINO_NULLABLE_ARGS: &str = "0101000000000000000000000000010000020000000100000000000000010000000000000000000000000000000000000000000000010000000000 \
    000000000000010000000000000000000000010100000007000000010100000000000000000000000000000000000100000000000f000000000000 \
    0001020000000000000000000000000000000000000000000000000000000100000000000000000000000100000000000000000000000102000000 \
    0100000000000000ffffffffffffffff00000000000000000000000000000000020000000100000004000000000000000000000002000000010000 \
    000100000000000000000000000000e03f020000000000000000000000000000000000000009010000000000000000000000000000003322110055 \
    4477668899aabbccddeeff";

#[test]
fn nino_nullable_as_dotnet_writes_it() {
    use shapes::{BoxType, NinoNullableArgs, TupleCell};
    let cell = TupleCell { a: 1, ..Default::default() };
    let value = NinoNullableArgs {
        r#enum: Some(1 << 40).into(),
        enums: Some(vec![Some(1).into(), None.into()]),
        cell: Some(cell).into(),
        one: Some(Box::new(BoxType { value: Some(7).into() })),
        wide: Some(Box::new(BoxType { value: Some(nino::Decimal { flags: 1 << 16, hi: 0, lo: 15 }).into() })),
        array: Some(Box::new(BoxType { value: Some(vec![None.into(), Some(cell).into()]) })),
        list: Some(Box::new(BoxType { value: Some(vec![Some(-1).into(), None.into()]) })),
        set: Some([Some(4).into(), None.into()].into_iter().collect()),
        map: Some([(1, Some(0.5).into()), (2, None.into())].into_iter().collect()),
        tuple: (
            9,
            Some(nino::Guid([
                0x33, 0x22, 0x11, 0, 0x55, 0x44, 0x77, 0x66, 0x88, 0x99, 0xaa, 0xbb, 0xcc, 0xdd, 0xee, 0xff,
            ]))
            .into(),
        ),
    };
    let expected = unhex(NINO_NULLABLE_ARGS);
    assert_eq!(nino::serialize(&Some(Box::new(value.clone()))).unwrap(), expected);
    assert_eq!(nino::deserialize_exact::<Option<Box<NinoNullableArgs>>>(&expected).unwrap(), Some(Box::new(value)));
    // What .NET's untrusted mode rejects: a byte above the presence's first (One, a type argument, at 78), and a
    // byte in a value that is absent (the second of Enums, at 37).
    for at in [78 + 3, 37 + 8] {
        let mut bad = expected.clone();
        bad[at] = 1;
        assert!(nino::deserialize_exact::<Option<Box<NinoNullableArgs>>>(&bad).is_err(), "byte {at}");
    }
}

#[test]
fn generated_fuzz() {
    on_large_stack(fuzz);
}

/// The body traits carry each type's id, as the derive's do: a sealed class, a subtype behind a type id and a struct.
#[test]
fn body_traits_carry_type_ids() {
    use nino::{NinoReadBody, NinoWriteBody};
    use nino_types::{AnimalSlot, BclRawHost, Cat};
    fn ids<T: NinoReadBody + NinoWriteBody>() -> (i32, i32) {
        (<T as NinoReadBody>::TYPE_ID, <T as NinoWriteBody>::TYPE_ID)
    }
    assert_eq!(ids::<AnimalSlot>(), (AnimalSlot::NINO_TYPE_ID, AnimalSlot::NINO_TYPE_ID));
    assert_eq!(ids::<Cat>(), (Cat::NINO_TYPE_ID, Cat::NINO_TYPE_ID));
    assert_eq!(ids::<BclRawHost>(), (BclRawHost::NINO_TYPE_ID, BclRawHost::NINO_TYPE_ID));
    assert_ne!(Cat::NINO_TYPE_ID, 0);
}

/// A closed type of a generic class behind a type id: its slot takes the closed types assignable to it, by the ids of
/// their closed .NET names, and no other.
#[test]
fn generic_slots_round_trip() {
    use shapes::{MoreOpen, Open, OpenInt32Ref, OpenUse};
    for open in [
        Some(OpenInt32Ref::MoreOpenInt32(Box::new(MoreOpen { value: 1, extra: 2 }))),
        Some(OpenInt32Ref::OpenInt32(Box::new(Open { value: 3 }))),
        None,
    ] {
        let value = OpenUse { open };
        let bytes = nino::serialize(&Some(Box::new(value.clone()))).unwrap();
        let back: Option<Box<OpenUse>> = nino::deserialize_exact(&bytes).unwrap();
        assert_eq!(back.as_deref(), Some(&value));
    }
    let value = OpenUse { open: Some(OpenInt32Ref::MoreOpenInt32(Box::new(MoreOpen { value: 1, extra: 2 }))) };
    let bytes = nino::serialize(&Some(Box::new(value))).unwrap();
    // [null flag 1][MoreOpen<int>'s id]...
    assert_eq!(bytes.get(1..5), Some(&nino::type_id("Shapes.Generic.MoreOpen<System.Int32>").to_le_bytes()[..]));
    let mut wrong = bytes.clone();
    wrong.splice(1..5, nino::type_id("Shapes.Generic.MoreOpen<System.Int64>").to_le_bytes());
    assert!(nino::deserialize_exact::<Option<Box<OpenUse>>>(&wrong).is_err());

    // In a generic definition the slot is a type parameter (OpenHolder<T, S0>), bound to the closed slot's enum.
    use shapes::{OpenHolder, OpenHolderUse, OpenInt64Ref};
    let holder = OpenHolderUse {
        holder: Some(Box::new(OpenHolder::<i64, OpenInt64Ref> {
            inner: Some(OpenInt64Ref::MoreOpenInt64(Box::new(MoreOpen { value: 3, extra: 4 }))),
            all: Some(vec![
                Some(OpenInt64Ref::OpenInt64(Box::new(Open { value: 5 }))),
                None,
                Some(OpenInt64Ref::MoreOpenInt64(Box::new(MoreOpen { value: 6, extra: 0 }))),
            ]),
            ..Default::default()
        })),
    };
    let bytes = nino::serialize(&Some(Box::new(holder.clone()))).unwrap();
    let back: Option<Box<OpenHolderUse>> = nino::deserialize_exact(&bytes).unwrap();
    assert_eq!(back.as_deref(), Some(&holder));
}
