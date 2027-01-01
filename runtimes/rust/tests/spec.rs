//! The worked examples of the specification (docs/spec/wire-format.md, Appendix A and 7.10), byte for byte.

mod samples;

use nino::{deserialize, deserialize_exact, serialize, type_id, ErrorKind, NinoNullable, NullableSlot, Utf8};
use samples::*;

fn hex(s: &str) -> Vec<u8> {
    let s: String = s.chars().filter(|c| !c.is_whitespace() && *c != '|').collect();
    (0..s.len()).step_by(2).map(|i| u8::from_str_radix(&s[i..i + 2], 16).unwrap()).collect()
}

#[test]
fn a1_small() {
    let v = Some(Small { a: 1, b: Some("a".into()) });
    let bytes = serialize(&v).unwrap();
    assert_eq!(bytes, hex("01 01000000 0361"));
    assert_eq!(deserialize_exact::<Option<Small>>(&bytes).unwrap(), v);
    assert_eq!(serialize(&None::<Small>).unwrap(), hex("00"));
    assert_eq!(deserialize::<Option<Small>>(&hex("00")).unwrap(), None);
    // The declared type is not nullable: null is an error.
    assert_eq!(deserialize::<Small>(&hex("00")).unwrap_err().kind(), ErrorKind::UnexpectedNull);
    assert_eq!(type_id("Spec.Small") as u32, 0xF8B7D639);
}

#[test]
fn a2_polymorphism() {
    let v = vec![
        Some(Shape::Circle(Box::new(Circle { id: 1, r: 1.0 }))),
        Some(Shape::Square(Box::new(Square { id: 2, side: 2.0 }))),
        None,
    ];
    let bytes = serialize(&v).unwrap();
    assert_eq!(bytes, hex("03000000 AC2BC0ED 01000000 0000803F 1F27E78F 02000000 00000040 00000000"));
    assert_eq!(deserialize_exact::<Vec<Option<Shape>>>(&bytes).unwrap(), v);
    assert_eq!(Circle::NINO_TYPE_ID as u32, 0xEDC02BAC);
    assert_eq!(Square::NINO_TYPE_ID as u32, 0x8FE7271F);
    assert_eq!(type_id("Spec.Box<System.Int32>") as u32, 0x6781EE38);
    assert_eq!(type_id("Spec.Open") as u32, 0x8213CC32);

    // An id outside the hierarchy is rejected, with the id in the error.
    let mut bad = bytes.clone();
    bad[4] ^= 1;
    let err = deserialize::<Vec<Option<Shape>>>(&bad).unwrap_err();
    assert_eq!(err.kind(), ErrorKind::UnknownTypeId);
}

#[test]
fn a3_keyed() {
    let v = Some(Keyed { id: 1, name: Some("n".into()), score: 2 });
    let bytes = serialize(&v).unwrap();
    let expected =
        hex("01 26000000 4819C498 04000000 01000000 E2B38530 02000000 036E 4DB14A04 08000000 0200000000000000");
    assert_eq!(bytes, expected);
    assert_eq!(deserialize_exact::<Option<Keyed>>(&bytes).unwrap(), v);

    let null_name = serialize(&Some(Keyed { id: 1, name: None, score: 2 })).unwrap();
    assert_eq!(&null_name[1..5], &hex("25000000")[..]);
    assert_eq!(&null_name[17..26], &hex("E2B38530 01000000 00")[..]);

    // The former name's key is read too; unknown keys are skipped; order does not matter.
    let former = hex("01 20000000 959DA293 02000000 036E 01020304 02000000 AAAA 4819C498 04000000 01000000");
    let read = deserialize_exact::<Option<Keyed>>(&former).unwrap().unwrap();
    assert_eq!(read, Keyed { id: 1, name: Some("n".into()), score: 0 });

    // A member running past its entry is an error.
    let short = hex("01 0C000000 4819C498 02000000 01000000");
    assert!(deserialize::<Option<Keyed>>(&short).is_err());
}

#[test]
fn a3_version_tolerant() {
    let leaf = TolLeaf { a: 1, b: 7 };
    let as_leaf = serialize(&Some(leaf.clone())).unwrap();
    assert_eq!(as_leaf, hex("01 08000000 01000000 07000000"));
    let as_base = serialize(&Some(TolBase::Leaf(Box::new(leaf.clone())))).unwrap();
    assert_eq!(as_base, hex("7730462B 08000000 01000000 07000000"));
    assert_eq!(deserialize_exact::<Option<TolBase>>(&as_base).unwrap(), Some(TolBase::Leaf(Box::new(leaf))));

    // An older reader skips what it does not know.
    let mut r = nino::Reader::new(&as_leaf);
    let old: Option<TolBaseOnly> = r.read().unwrap();
    assert_eq!(old, Some(TolBaseOnly { a: 1 }));
    assert_eq!(r.remaining(), 0);

    // A newer reader defaults what is missing.
    let older = hex("01 04000000 01000000");
    assert_eq!(deserialize_exact::<Option<TolLeaf>>(&older).unwrap(), Some(TolLeaf { a: 1, b: 0 }));

    // A region longer than the data, or a member past the region's end.
    assert_eq!(
        deserialize::<Option<TolLeaf>>(&hex("01 09000000 01000000 07000000")).unwrap_err().kind(),
        ErrorKind::InvalidLength
    );
    assert_eq!(
        deserialize::<Option<TolLeaf>>(&hex("01 06000000 01000000 0700")).unwrap_err().kind(),
        ErrorKind::UnexpectedEnd
    );
    assert!(deserialize::<Option<TolLeaf>>(&hex("01 FFFFFFFF")).is_err());
}

#[test]
fn a4_strings() {
    let v = Some(Strings { def: Some("x".into()), u8: Some(Utf8("é😀".into())) });
    let bytes = serialize(&v).unwrap();
    assert_eq!(bytes, hex("01 0378 04 06 C3A9F09F9880"));
    assert_eq!(deserialize_exact::<Option<Strings>>(&bytes).unwrap(), v);

    let def = |s: Option<&str>| serialize(&s.map(String::from)).unwrap();
    assert_eq!(def(None), hex("00"));
    assert_eq!(def(Some("")), hex("01"));
    assert_eq!(def(Some("abc")), hex("07 616263"));
    assert_eq!(def(Some("é")), hex("03 E9"));
    assert_eq!(def(Some("a中")), hex("04 6100 2D4E"));
    assert_eq!(def(Some("😀")), hex("04 3DD8 00DE"));

    let u8 = |s: Option<&str>| serialize(&s.map(|s| Utf8(s.into()))).unwrap();
    assert_eq!(u8(None), hex("00"));
    assert_eq!(u8(Some("")), hex("01"));
    assert_eq!(u8(Some("abc")), hex("04 03 616263"));

    // A lone surrogate: a String reads it as U+FFFD, a WideString keeps it and writes it back.
    let lone = hex("04 6100 00D8");
    assert_eq!(deserialize_exact::<String>(&lone).unwrap(), "a\u{FFFD}");
    let wide = deserialize_exact::<nino::WideString>(&lone).unwrap();
    assert_eq!(wide.0, vec![0x61, 0xD800]);
    assert_eq!(serialize(&wide).unwrap(), lone);
    // .NET writes "a\uD800" as UTF-8 with U+FFFD: that is what a String holds.
    assert_eq!(u8(Some("a\u{FFFD}")), hex("03 04 61EFBFBD"));
}

#[test]
fn a6_raw_nullables() {
    let slots = |values: &[Option<i64>]| values.iter().copied().map(NullableSlot).collect::<Vec<_>>();
    let v = slots(&[Some(1), None]);
    let bytes = serialize(&v).unwrap();
    assert_eq!(bytes, hex("02000000 01 00000000000000 0100000000000000 00000000000000000000000000000000"));
    assert_eq!(deserialize_exact::<Vec<NullableSlot<i64>>>(&bytes).unwrap(), v);

    let v = vec![NullableSlot(Some(1i32)), NullableSlot(None)];
    assert_eq!(serialize(&v).unwrap(), hex("02000000 01000000 01000000 00000000 00000000"));
    // A Vec of Options is a presence byte and the value an element: what .NET writes for a T? whose T is not raw.
    assert_eq!(serialize(&vec![Some(1i32), None]).unwrap(), hex("02000000 01 01000000 00"));
    assert_eq!(serialize(&Some(7i32)).unwrap(), hex("01 07000000"));
    assert_eq!(serialize(&None::<i64>).unwrap(), hex("00"));

    // Int128 is aligned to 16 in the canonical layout (5.2): the value 16 bytes after the flag, as .NET writes it.
    let v = vec![NullableSlot(Some(5i128))];
    let bytes = serialize(&v).unwrap();
    assert_eq!(bytes, hex("01000000 01 000000000000000000000000000000 05000000000000000000000000000000"));
    assert_eq!(deserialize_exact::<Vec<NullableSlot<i128>>>(&bytes).unwrap(), v);

    // Padding and flags are checked.
    assert_eq!(
        deserialize::<Vec<NullableSlot<i32>>>(&hex("01000000 02000000 01000000")).unwrap_err().kind(),
        ErrorKind::InvalidPresence
    );
    for malformed in ["01000000 00000000 01000000", "01000000 00010000 00000000", "01000000 01010000 01000000"] {
        assert_eq!(
            deserialize_exact::<Vec<NullableSlot<i32>>>(&hex(malformed)).unwrap_err().kind(),
            ErrorKind::InvalidBits
        );
    }
    // An Option of the list is its null (a length of -1), and a list read into keeps its allocation.
    assert_eq!(serialize(&None::<Vec<NullableSlot<i32>>>).unwrap(), hex("ffffffff"));
    let mut reused = Vec::with_capacity(8);
    nino::deserialize_into(&hex("01000000 01000000 09000000"), &mut reused).unwrap();
    assert_eq!((reused.as_slice(), reused.capacity()), ([NullableSlot(Some(9i32))].as_slice(), 8));
}

/// A raw `T?` is the slot of 6.2 as the element of every sequence (`NullableSlot<T>`): the bytes of a `T?[]` in a
/// queue, a set, a grid and nested; a single value (a map's value, a pair's item) stays a presence byte and the value.
#[test]
fn a6_raw_nullable_elements() {
    use nino::Grid;
    use std::collections::{BTreeMap, BTreeSet, HashSet, VecDeque};

    // Queue<int?> {5, null}, as int?[] {5, null}.
    let queue = VecDeque::from([NullableSlot(Some(5i32)), NullableSlot(None)]);
    let bytes = serialize(&queue).unwrap();
    assert_eq!(bytes, hex("02000000 01000000 05000000 00000000 00000000"));
    assert_eq!(serialize(&vec![NullableSlot(Some(5i32)), NullableSlot(None)]).unwrap(), bytes);
    assert_eq!(deserialize_exact::<VecDeque<NullableSlot<i32>>>(&bytes).unwrap(), queue);
    assert_eq!(deserialize_exact::<HashSet<NullableSlot<i32>>>(&bytes).unwrap().len(), 2);
    // SortedSet<long?> {null, 7}: 16 bytes an element.
    let sorted = BTreeSet::from([NullableSlot(None), NullableSlot(Some(7i64))]);
    let bytes = serialize(&sorted).unwrap();
    assert_eq!(bytes, hex("02000000 00000000000000000000000000000000 0100000000000000 0700000000000000"));
    assert_eq!(deserialize_exact::<BTreeSet<NullableSlot<i64>>>(&bytes).unwrap(), sorted);
    // int?[1,2] {{5, null}}, and List<HashSet<int?>> {{5}}.
    let grid = Grid::new([1, 2], vec![NullableSlot(Some(5i32)), NullableSlot(None)]).unwrap();
    let bytes = serialize(&grid).unwrap();
    assert_eq!(bytes, hex("01000000 02000000 01000000 05000000 00000000 00000000"));
    assert_eq!(deserialize_exact::<Grid<NullableSlot<i32>, 2>>(&bytes).unwrap(), grid);
    let nested = vec![HashSet::from([NullableSlot(Some(5i32))])];
    assert_eq!(serialize(&nested).unwrap(), hex("01000000 01000000 01000000 05000000"));
    // Dictionary<int, long?> {1: null, 2: 7}: single values.
    let map = BTreeMap::from([(1i32, None), (2, Some(7i64))]);
    assert_eq!(serialize(&map).unwrap(), hex("02000000 01000000 00 02000000 01 0700000000000000"));

    // A presence byte other than 0 or 1 is rejected in every container, an element read twice in a set, and the
    // elements written as single values (10 bytes where two slots are 16).
    let read = |text: &str| deserialize_exact::<HashSet<NullableSlot<i32>>>(&hex(text)).map(|_| ());
    assert_eq!(read("01000000 02000000 07000000").unwrap_err().kind(), ErrorKind::InvalidPresence);
    assert_eq!(read("02000000 00000000 00000000 00000000 00000000").unwrap_err().kind(), ErrorKind::DuplicateKey);
    assert!(read("02000000 01 01000000 01 02000000").is_err());
    let flag = hex("01000000 01000000 ff000000 07000000");
    assert_eq!(deserialize_exact::<Grid<NullableSlot<i32>, 2>>(&flag).unwrap_err().kind(), ErrorKind::InvalidPresence);
    // A null element whose value bytes are not zero is not canonical (spec §9.3).
    assert_eq!(read("02000000 00000000 00000000 00000000 01000000").unwrap_err().kind(), ErrorKind::InvalidBits);
}

/// .NET's `NinoNullable<T>`: its memory wherever it is, a presence and a value of a `T` each. Not the bytes of a
/// `T?`, but for a run of a `T` as large as its alignment.
#[test]
fn nino_nullable_is_its_memory() {
    let price = NinoNullable(Some(nino::Decimal { flags: 1 << 16, hi: 0, lo: 15 })); // 1.5
    let bytes = serialize(&price).unwrap();
    assert_eq!(bytes, hex("01000000000000000000000000000000 00000100 00000000 0f00000000000000"));
    assert_eq!(deserialize_exact::<NinoNullable<nino::Decimal>>(&bytes).unwrap(), price);
    assert_eq!(serialize(&NinoNullable::<nino::Decimal>(None)).unwrap(), [0u8; 32]);
    assert_eq!(serialize(&price.0).unwrap(), hex("01 00000100 00000000 0f00000000000000"));

    let run = vec![NinoNullable(Some(5i32)), NinoNullable(None)];
    let bytes = serialize(&run).unwrap();
    assert_eq!(bytes, hex("02000000 01000000 05000000 00000000 00000000"));
    assert_eq!(deserialize_exact::<Vec<NinoNullable<i32>>>(&bytes).unwrap(), run);
    assert_eq!(serialize(&vec![NullableSlot(Some(5i32)), NullableSlot(None)]).unwrap(), bytes);
    // A wider T: 32 bytes an element, where a decimal?[] element is 24.
    assert_eq!(serialize(&vec![price]).unwrap().len(), 4 + 32);
    assert_eq!(serialize(&vec![NullableSlot(price.0)]).unwrap().len(), 4 + 24);

    // What .NET's untrusted mode rejects: a presence other than 0 or 1, a byte above its first, a byte in a value
    // that is absent; and the value's own checks where it is present (a decimal's scale).
    let read = |text: &str| deserialize_exact::<NinoNullable<i32>>(&hex(text)).map(|v| v.0);
    assert_eq!(read("01000000 07000000").unwrap(), Some(7));
    assert_eq!(read("02000000 07000000").unwrap_err().kind(), ErrorKind::InvalidPresence);
    assert_eq!(read("01000100 07000000").unwrap_err().kind(), ErrorKind::InvalidBits);
    assert_eq!(read("00000000 07000000").unwrap_err().kind(), ErrorKind::InvalidBits);
    assert!(read("01000000 070000").is_err());
    let scale = hex("01000000000000000000000000000000 0000c800 00000000 0f00000000000000");
    assert!(deserialize_exact::<NinoNullable<nino::Decimal>>(&scale).is_err());
}

/// `{ byte A; Int128 B; }`: B at 16, 32 bytes (the specification, 5.2). Through the derive, which sets the ALIGN.
#[cfg(feature = "derive")]
#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
struct WideField {
    a: u8,
    b: i128,
}

#[cfg(feature = "derive")]
#[test]
fn canonical_layout_int128_field() {
    let v = WideField { a: 1, b: -2 };
    let bytes = serialize(&v).unwrap();
    assert_eq!(bytes, hex("01 000000000000000000000000000000 FEFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF"));
    assert_eq!(deserialize_exact::<WideField>(&bytes).unwrap(), v);
}

#[test]
fn deep_link_first_131() {
    let chain = LinkFirst::chain(131);
    let bytes = serialize(&chain).unwrap();
    let mut expected = vec![1u8; 129];
    for v in (1..=128i32).rev() {
        expected.extend_from_slice(&v.to_le_bytes());
    }
    expected.extend(hex("01 01 00 83000000 82000000 81000000"));
    assert_eq!(bytes, expected);

    let back: Option<Box<LinkFirst>> = deserialize_exact(&bytes).unwrap();
    assert_eq!(LinkFirst::values(back.as_deref()), (1..=131).collect::<Vec<_>>());
}

#[test]
fn deep_link_first_long() {
    // Every 128 levels go to the end of the previous batch: no recursion past 128 bodies in either direction.
    for n in [127, 128, 129, 255, 256, 257, 1000, 100_000] {
        let chain = LinkFirst::chain(n);
        let bytes = serialize(&chain).unwrap();
        let back: Option<Box<LinkFirst>> = deserialize_exact(&bytes).unwrap();
        assert_eq!(LinkFirst::values(back.as_deref()), (1..=n).collect::<Vec<_>>(), "n = {n}");
    }
}

#[test]
fn deep_link_tol_130() {
    let chain = LinkTol::chain(130);
    let bytes = serialize(&chain).unwrap();
    assert_eq!(bytes.len(), 1183);
    assert_eq!(&bytes[..23], &hex("01 9A040080 01000000 01 73040000 02000000 01 6A040000")[..]);
    let tail = hex("05000000 80000000 01 7C040000 12000000 0E000000 81000000 01 05000000 82000000 00 7C040000");
    assert_eq!(&bytes[bytes.len() - tail.len()..], &tail[..]);

    let back: Option<Box<LinkTol>> = deserialize_exact(&bytes).unwrap();
    assert_eq!(LinkTol::values(back.as_deref()), (1..=130).collect::<Vec<_>>());
}

#[test]
fn deep_link_tol_long() {
    for n in [1, 128, 129, 130, 256, 257, 300, 1000, 20_000] {
        let chain = LinkTol::chain(n);
        let bytes = serialize(&chain).unwrap();
        let back: Option<Box<LinkTol>> = deserialize_exact(&bytes).unwrap();
        assert_eq!(LinkTol::values(back.as_deref()), (1..=n).collect::<Vec<_>>(), "n = {n}");
        assert_eq!(serialize(&back).unwrap(), bytes);
    }
}

#[test]
fn deep_keyed_130() {
    let chain = LinkKeyed::chain(130);
    let bytes = serialize(&chain).unwrap();
    assert_eq!(&bytes[..14], &hex("01 BA0C0080 3A11A6C9 680C0000 01")[..]);
    assert_eq!(&bytes[bytes.len() - 4..], &hex("7C0C0000")[..]);
    let back: Option<Box<LinkKeyed>> = deserialize_exact(&bytes).unwrap();
    assert_eq!(LinkKeyed::values(back.as_deref()), (1..=130).collect::<Vec<_>>());
    for n in [129, 400, 5000] {
        let chain = LinkKeyed::chain(n);
        let bytes = serialize(&chain).unwrap();
        let back: Option<Box<LinkKeyed>> = deserialize_exact(&bytes).unwrap();
        assert_eq!(LinkKeyed::values(back.as_deref()), (1..=n).collect::<Vec<_>>());
    }
}

#[test]
fn deep_tree_in_lists() {
    for (depth, width) in [(130, 1), (130, 4), (300, 3), (600, 2)] {
        let tree = Tree::comb(depth, width);
        let bytes = serialize(&Some(tree.clone())).unwrap();
        let back: Option<Tree> = deserialize_exact(&bytes).unwrap();
        assert!(back.as_ref() == Some(&tree), "depth {depth} width {width}");
        assert_eq!(serialize(&back).unwrap(), bytes);
        // The tree's own drop recurses: forget the deep ones instead of overflowing the test's stack.
        std::mem::forget(back);
        std::mem::forget(tree);
    }
}

#[test]
fn deep_polymorphic() {
    for n in [1, 128, 129, 130, 700] {
        let chain = Some(Node::chain(n));
        let bytes = serialize(&chain).unwrap();
        let back: Option<Node> = deserialize_exact(&bytes).unwrap();
        assert!(back == chain, "n = {n}");
        assert_eq!(serialize(&back).unwrap(), bytes);
        std::mem::forget(back);
        std::mem::forget(chain);
    }
}

#[test]
fn deep_non_deferrable() {
    // Inline up to 512 open bodies, then an error, writing and reading alike.
    let ok = Rec::chain(512);
    let bytes = serialize(&ok).unwrap();
    assert_eq!(bytes.len(), 513);
    assert!(deserialize_exact::<Option<Box<Rec>>>(&bytes).is_ok());
    let deep = Rec::chain(513);
    assert_eq!(serialize(&deep).unwrap_err().kind(), ErrorKind::TooDeep);
    let mut bytes = vec![1u8; 513];
    bytes.push(0);
    assert_eq!(deserialize::<Option<Box<Rec>>>(&bytes).unwrap_err().kind(), ErrorKind::TooDeep);
}

#[test]
fn counted_bodies_close_with_or_without_the_outer_count() {
    let mut r = nino::Reader::new(&[]);
    for _ in 0..512 {
        r.enter_struct().unwrap();
    }
    assert_eq!(r.enter_struct().unwrap_err().kind(), ErrorKind::TooDeep);
    // Each way of closing a body makes room for one more, and for no second.
    r.exit_struct();
    let outer = r.enter_struct().unwrap();
    assert_eq!(r.enter_struct().unwrap_err().kind(), ErrorKind::TooDeep);
    r.leave_struct(outer);
    r.enter_struct().unwrap();
    assert_eq!(r.enter_struct().unwrap_err().kind(), ErrorKind::TooDeep);
}

#[test]
fn deep_inline_deferrable_is_read_lazily() {
    // 1 000 000 presence bytes of a deferrable chain, then nothing: deferred, not recursed into, and an error.
    let bytes = vec![1u8; 1_000_000];
    assert_eq!(deserialize::<Option<Box<LinkFirst>>>(&bytes).unwrap_err().kind(), ErrorKind::UnexpectedEnd);
}

#[test]
fn deep_in_region_needs_a_section() {
    let chain = LinkTol::chain(130);
    let mut bytes = serialize(&chain).unwrap();
    // Clear the section flag: the queued bodies have nowhere to come from.
    bytes[4] &= 0x7F;
    assert!(deserialize::<Option<Box<LinkTol>>>(&bytes).is_err());
}
