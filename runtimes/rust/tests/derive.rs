//! `#[derive(NinoRead, NinoWrite)]` against the conformance corpus: the corpus's plain, version-tolerant, keyed,
//! raw and polymorphic types declared with the derive, each checked at compile time against the layout the corpus
//! publishes for it, then every case of those types read and written back byte for byte, and every malicious case
//! and truncated prefix rejected.

#![allow(clippy::unwrap_used)]

use indexmap::{IndexMap, IndexSet};
use nino::{
    BigInteger, DateOnly, DateTime, DateTimeOffset, Decimal, Grid, Guid, Half, NinoNullable, NinoRead, NinoWrite,
    NullableSlot, TimeOnly, TimeSpan, Version, WideString,
};
use std::path::{Path, PathBuf};

/// Adds the serde derives (behind the `serde` feature) the templates add to generated types, with their naming
/// policy.
macro_rules! nino_types {
    ($($item:item)*) => {$(
        #[cfg_attr(feature = "serde", derive(serde::Serialize, serde::Deserialize), serde(rename_all = "camelCase"))]
        $item
    )*};
}

nino_types! {

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x14BD31D3; deferrable=true; members=I8:sbyte:raw(1);U8:byte:raw(1);I16:short:raw(2);U16:ushort:raw(2);I32:int:raw(4);U32:uint:raw(4);I64:long:raw(8);U64:ulong:raw(8);I128:System.Int128:raw(16){_lower:ulong@0:raw(8),_upper:ulong@8:raw(8)};U128:System.UInt128:raw(16){_lower:ulong@0:raw(8),_upper:ulong@8:raw(8)}")]
pub struct Integers {
    pub i8: i8,
    pub u8: u8,
    pub i16: i16,
    pub u16: u16,
    pub i32: i32,
    pub u32: u32,
    pub i64: i64,
    pub u64: u64,
    pub i128: i128,
    pub u128: u128,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x3504C24D; deferrable=true; members=F16:System.Half:raw(2);F32:float:raw(4);F64:double:raw(8)")]
pub struct Floats {
    pub f16: Half,
    pub f32: f32,
    pub f64: f64,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xD2727283; deferrable=true; members=Flag:bool:raw(1);Char:char:raw(2);Decimal:decimal:raw(16);Guid:System.Guid:raw(16);Span:System.TimeSpan:raw(8);Date:System.DateOnly:raw(4);Time:System.TimeOnly:raw(8)")]
pub struct Scalars {
    pub flag: bool,
    /// A C# char: one UTF-16 code unit.
    pub char: u16,
    pub decimal: Decimal,
    pub guid: Guid,
    pub span: TimeSpan,
    pub date: DateOnly,
    pub time: TimeOnly,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x004F73C1; deferrable=true; members=Utc:System.DateTime:raw(8);Local:System.DateTime:raw(8);Unspecified:System.DateTime:raw(8);Offset:System.DateTimeOffset:datetimeoffset")]
pub struct Dates {
    pub utc: DateTime,
    pub local: DateTime,
    pub unspecified: DateTime,
    pub offset: DateTimeOffset,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x47EFBBD6; deferrable=true; members=A:Conformance.E8:raw(1);B:Conformance.EU8:raw(1);C:Conformance.E16:raw(2);D:Conformance.EU16:raw(2);E:Conformance.E32:raw(4);F:Conformance.EU32:raw(4);G:Conformance.E64:raw(8);H:Conformance.EU64:raw(8);Flags:Conformance.Permissions:raw(1);Wide:Conformance.WideFlags:raw(8);Array:Conformance.E32[]:seq(raw(4))")]
pub struct Enums {
    pub a: i8,
    pub b: u8,
    pub c: i16,
    pub d: u16,
    pub e: i32,
    pub f: u32,
    pub g: i64,
    pub h: u64,
    pub flags: u8,
    pub wide: u64,
    pub array: Option<Vec<i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xD56E77DA; deferrable=true; members=Big:System.Numerics.BigInteger:bigint;Version:System.Version:version")]
pub struct BigValues {
    pub big: BigInteger,
    pub version: Option<Version>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xCDBD0018; deferrable=true; members=Text:string:string;Utf8:string:utf8")]
pub struct Strings {
    /// Lone surrogates kept.
    pub text: Option<WideString>,
    #[nino(utf8)]
    pub utf8: Option<String>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x744CD3F6; deferrable=true; members=Array:string[]:seq(string);List:System.Collections.Generic.List<string>:seq(string);Utf8A:string:utf8;Plain:string:string;Utf8B:string:utf8")]
pub struct StringCollections {
    pub array: Option<Vec<Option<WideString>>>,
    pub list: Option<Vec<Option<String>>>,
    #[nino(utf8)]
    pub utf8_a: Option<String>,
    pub plain: Option<String>,
    #[nino(utf8)]
    pub utf8_b: Option<String>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x40CE351F; deferrable=true; members=Array:byte[]:seq(raw(1));List:System.Collections.Generic.List<byte>:seq(raw(1));Signed:sbyte[]:seq(raw(1))")]
pub struct Bytes {
    pub array: Option<Vec<u8>>,
    pub list: Option<Vec<u8>>,
    pub signed: Option<Vec<i8>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x964B64BA; deferrable=true; members=X:int:raw(4);Y:int:raw(4)")]
pub struct Point {
    pub x: i32,
    pub y: i32,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x8EDDB9E8; deferrable=true; members=Value:long:raw(8);Text:string:string;Point:Conformance.Point:type(Conformance.Point)")]
pub struct Inner {
    pub value: i64,
    pub text: Option<String>,
    pub point: Option<Box<Point>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xD25B7AB3; deferrable=true; members=First:Conformance.Point:type(Conformance.Point);Second:Conformance.Point:type(Conformance.Point);Inner:Conformance.Inner:type(Conformance.Inner)")]
pub struct Middle {
    pub first: Option<Box<Point>>,
    pub second: Option<Box<Point>>,
    pub inner: Option<Box<Inner>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x3F58E13F; deferrable=true; members=Name:string:string;Point:Conformance.Point:type(Conformance.Point);Middle:Conformance.Middle:type(Conformance.Middle)")]
pub struct Outer {
    pub name: Option<String>,
    pub point: Option<Box<Point>>,
    pub middle: Option<Box<Middle>>,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x53124224; deferrable=false; members=raw(8){X:float@0:raw(4),Y:float@4:raw(4)}")]
pub struct Vec2 {
    pub x: f32,
    pub y: f32,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x2ACAE976; deferrable=false; members=raw(16){A:byte@0:raw(1),B:long@8:raw(8)}")]
pub struct Padded {
    pub a: u8,
    pub b: i64,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x0E07F8DB; deferrable=false; members=raw(12){A:byte@0:raw(1),B:short@2:raw(2),C:int@4:raw(4),D:byte@8:raw(1)}")]
pub struct Mixed {
    pub a: u8,
    pub b: i16,
    pub c: i32,
    pub d: u8,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0xEF24AAA6; deferrable=false; members=raw(11){A:byte@0:raw(1),B:long@1:raw(8),C:short@9:raw(2)}", pack = 1)]
pub struct Packed {
    pub a: u8,
    pub b: i64,
    pub c: i16,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0xB3C0D1F7; deferrable=false; members=raw(16){A:int@0:raw(4)}", size = 16)]
pub struct Sized {
    pub a: i32,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x062D377B; deferrable=false; members=raw(32){Inner:Conformance.Padded@0:raw(16){A:byte@0:raw(1),B:long@8:raw(8)},Position:Conformance.Vec2@16:raw(8){X:float@0:raw(4),Y:float@4:raw(4)},Kind:Conformance.EU8@24:raw(1),Flag:bool@25:raw(1)}")]
pub struct Nested {
    pub inner: Padded,
    pub position: Vec2,
    pub kind: u8,
    pub flag: bool,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x18A30154; deferrable=false; members=raw")]
pub struct EmptyStruct {}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=false; id=0x344F08B8; deferrable=false; members=Name:string:string;Weight:int:raw(4)")]
pub struct Label {
    pub name: Option<String>,
    pub weight: i32,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x24768402; deferrable=true; members=Vec:Conformance.Vec2:raw(8){X:float@0:raw(4),Y:float@4:raw(4)};Padded:Conformance.Padded:raw(16){A:byte@0:raw(1),B:long@8:raw(8)};Mixed:Conformance.Mixed:raw(12){A:byte@0:raw(1),B:short@2:raw(2),C:int@4:raw(4),D:byte@8:raw(1)};Packed:Conformance.Packed:raw(11){A:byte@0:raw(1),B:long@1:raw(8),C:short@9:raw(2)};Sized:Conformance.Sized:raw(16){A:int@0:raw(4)};Nested:Conformance.Nested:raw(32){Inner:Conformance.Padded@0:raw(16){A:byte@0:raw(1),B:long@8:raw(8)},Position:Conformance.Vec2@16:raw(8){X:float@0:raw(4),Y:float@4:raw(4)},Kind:Conformance.EU8@24:raw(1),Flag:bool@25:raw(1)};Label:Conformance.Label:type(Conformance.Label);VecArray:Conformance.Vec2[]:seq(raw(8){X:float@0:raw(4),Y:float@4:raw(4)});PaddedList:System.Collections.Generic.List<Conformance.Padded>:seq(raw(16){A:byte@0:raw(1),B:long@8:raw(8)});MixedArray:Conformance.Mixed[]:seq(raw(12){A:byte@0:raw(1),B:short@2:raw(2),C:int@4:raw(4),D:byte@8:raw(1)});Labels:Conformance.Label[]:seq(type(Conformance.Label));RawTuple:System.ValueTuple<byte, long>:tuple(raw(1),raw(8));Tuple:System.ValueTuple<int, string>:tuple(raw(4),string);Pair:System.Collections.Generic.KeyValuePair<string, Conformance.Vec2>:pair(string,raw(8){X:float@0:raw(4),Y:float@4:raw(4)})")]
pub struct Structs {
    pub vec: Vec2,
    pub padded: Padded,
    pub mixed: Mixed,
    pub packed: Packed,
    pub sized: Sized,
    pub nested: Nested,
    pub label: Label,
    pub vec_array: Option<Vec<Vec2>>,
    pub padded_list: Option<Vec<Padded>>,
    pub mixed_array: Option<Vec<Mixed>>,
    pub labels: Option<Vec<Label>>,
    pub raw_tuple: (u8, i64),
    pub tuple: (i32, Option<String>),
    pub pair: (Option<String>, Vec2),
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x3920173C; deferrable=true; members=Int:System.Nullable<int>:nullable(raw(4));Long:System.Nullable<long>:nullable(raw(8));Double:System.Nullable<double>:nullable(raw(8));Bool:System.Nullable<bool>:nullable(raw(1));Guid:System.Nullable<System.Guid>:nullable(raw(16));Enum:System.Nullable<Conformance.E16>:nullable(raw(2));Vec:System.Nullable<Conformance.Vec2>:nullable(raw(8){X:float@0:raw(4),Y:float@4:raw(4)});Padded:System.Nullable<Conformance.Padded>:nullable(raw(16){A:byte@0:raw(1),B:long@8:raw(8)});Label:System.Nullable<Conformance.Label>:nullable(type(Conformance.Label));IntArray:System.Nullable<int>[]:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)});LongList:System.Collections.Generic.List<System.Nullable<long>>:seq(raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)});PaddedArray:System.Nullable<Conformance.Padded>[]:seq(raw(24){hasValue:bool@0:raw(1),value:Conformance.Padded@8:raw(16){A:byte@0:raw(1),B:long@8:raw(8)}});Map:System.Collections.Generic.Dictionary<int, System.Nullable<int>>:map(raw(4),nullable(raw(4)))")]
pub struct Nullables {
    pub int: Option<i32>,
    pub long: Option<i64>,
    pub double: Option<f64>,
    pub bool: Option<bool>,
    pub guid: Option<Guid>,
    pub r#enum: Option<i16>,
    pub vec: Option<Vec2>,
    pub padded: Option<Padded>,
    pub label: Option<Label>,
    pub int_array: Option<Vec<NullableSlot<i32>>>,
    pub long_list: Option<Vec<NullableSlot<i64>>>,
    pub padded_array: Option<Vec<NullableSlot<Padded>>>,
    pub map: Option<IndexMap<i32, Option<i32>>>,
}

/// Raw nullables as the elements of sets, grids and nested sequences: a slot each (`NullableSlot<T>`), where a map's
/// value and a pair's item are single values (`Option<T>`).
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xDB16AFA3; deferrable=true; members=IntSet:System.Collections.Generic.HashSet<System.Nullable<int>>:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)});LongSet:System.Collections.Generic.HashSet<System.Nullable<long>>:seq(raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)});Grid:System.Nullable<int>[,]:grid(2,raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)});PaddedGrid:System.Nullable<Conformance.Padded>[,]:grid(2,raw(24){hasValue:bool@0:raw(1),value:Conformance.Padded@8:raw(16){A:byte@0:raw(1),B:long@8:raw(8)}});Nested:System.Collections.Generic.List<System.Collections.Generic.HashSet<System.Nullable<int>>>:seq(seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}));Values:System.Collections.Generic.Dictionary<int, System.Nullable<long>>:map(raw(4),nullable(raw(8)));Pairs:System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, System.Nullable<int>>>:seq(pair(raw(4),nullable(raw(4))))")]
pub struct NullableSequences {
    pub int_set: Option<IndexSet<NullableSlot<i32>>>,
    pub long_set: Option<IndexSet<NullableSlot<i64>>>,
    pub grid: Option<Grid<NullableSlot<i32>, 2>>,
    pub padded_grid: Option<Grid<NullableSlot<Padded>, 2>>,
    pub nested: Option<Vec<Option<IndexSet<NullableSlot<i32>>>>>,
    pub values: Option<IndexMap<i32, Option<i64>>>,
    pub pairs: Option<Vec<(i32, Option<i32>)>>,
}

/// A raw struct holding .NET's `NinoNullable<T>`: each field its memory at its offset.
#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0xFEE5EE68; deferrable=false; members=raw(48){Tag:byte@0:raw(1),Count:Nino.Core.NinoNullable<int>@4:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)},Price:Nino.Core.NinoNullable<decimal>@16:raw(32){hasValue:bool@0:raw(1),value:decimal@16:raw(16)}}")]
pub struct NinoNullableFields {
    pub tag: u8,
    pub count: NinoNullable<i32>,
    pub price: NinoNullable<Decimal>,
}

/// .NET's `NinoNullable<T>` members: its memory wherever it is (a presence and a value of a `T` each), which is not
/// the bytes of a `T?`: `nino::NinoNullable<T>`, where a `T?` is an `Option<T>` or a `Vec<NullableSlot<T>>`.
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x66E9615A; deferrable=true; members=Long:Nino.Core.NinoNullable<long>:raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)};Decimal:Nino.Core.NinoNullable<decimal>:raw(32){hasValue:bool@0:raw(1),value:decimal@16:raw(16)};Guid:Nino.Core.NinoNullable<System.Guid>:raw(32){hasValue:bool@0:raw(1),value:System.Guid@16:raw(16)};Padded:Nino.Core.NinoNullable<Conformance.Padded>:raw(32){hasValue:bool@0:raw(1),value:Conformance.Padded@16:raw(16){A:byte@0:raw(1),B:long@8:raw(8)}};LongArray:Nino.Core.NinoNullable<long>[]:seq(raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)});LongList:System.Collections.Generic.List<Nino.Core.NinoNullable<long>>:seq(raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)});DecimalArray:Nino.Core.NinoNullable<decimal>[]:seq(raw(32){hasValue:bool@0:raw(1),value:decimal@16:raw(16)});DecimalList:System.Collections.Generic.List<Nino.Core.NinoNullable<decimal>>:seq(raw(32){hasValue:bool@0:raw(1),value:decimal@16:raw(16)});GuidArray:Nino.Core.NinoNullable<System.Guid>[]:seq(raw(32){hasValue:bool@0:raw(1),value:System.Guid@16:raw(16)});GuidList:System.Collections.Generic.List<Nino.Core.NinoNullable<System.Guid>>:seq(raw(32){hasValue:bool@0:raw(1),value:System.Guid@16:raw(16)});PaddedArray:Nino.Core.NinoNullable<Conformance.Padded>[]:seq(raw(32){hasValue:bool@0:raw(1),value:Conformance.Padded@16:raw(16){A:byte@0:raw(1),B:long@8:raw(8)}});PaddedList:System.Collections.Generic.List<Nino.Core.NinoNullable<Conformance.Padded>>:seq(raw(32){hasValue:bool@0:raw(1),value:Conformance.Padded@16:raw(16){A:byte@0:raw(1),B:long@8:raw(8)}});GuidQueue:System.Collections.Generic.Queue<Nino.Core.NinoNullable<System.Guid>>:seq(raw(32){hasValue:bool@0:raw(1),value:System.Guid@16:raw(16)});DecimalMap:System.Collections.Generic.Dictionary<int, Nino.Core.NinoNullable<decimal>>:map(raw(4),raw(32){hasValue:bool@0:raw(1),value:decimal@16:raw(16)});Fields:Conformance.NinoNullableFields:raw(48){Tag:byte@0:raw(1),Count:Nino.Core.NinoNullable<int>@4:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)},Price:Nino.Core.NinoNullable<decimal>@16:raw(32){hasValue:bool@0:raw(1),value:decimal@16:raw(16)}};FieldsArray:Conformance.NinoNullableFields[]:seq(raw(48){Tag:byte@0:raw(1),Count:Nino.Core.NinoNullable<int>@4:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)},Price:Nino.Core.NinoNullable<decimal>@16:raw(32){hasValue:bool@0:raw(1),value:decimal@16:raw(16)}})")]
pub struct NinoNullables {
    pub long: NinoNullable<i64>,
    pub decimal: NinoNullable<Decimal>,
    pub guid: NinoNullable<Guid>,
    pub padded: NinoNullable<Padded>,
    pub long_array: Option<Vec<NinoNullable<i64>>>,
    pub long_list: Option<Vec<NinoNullable<i64>>>,
    pub decimal_array: Option<Vec<NinoNullable<Decimal>>>,
    pub decimal_list: Option<Vec<NinoNullable<Decimal>>>,
    pub guid_array: Option<Vec<NinoNullable<Guid>>>,
    pub guid_list: Option<Vec<NinoNullable<Guid>>>,
    pub padded_array: Option<Vec<NinoNullable<Padded>>>,
    pub padded_list: Option<Vec<NinoNullable<Padded>>>,
    pub guid_queue: Option<Vec<NinoNullable<Guid>>>,
    pub decimal_map: Option<IndexMap<i32, NinoNullable<Decimal>>>,
    pub fields: NinoNullableFields,
    pub fields_array: Option<Vec<NinoNullableFields>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x3F6841B1; deferrable=true; members=LongArray:System.Nullable<long>[]:seq(raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)});DecimalArray:System.Nullable<decimal>[]:seq(raw(24){hasValue:bool@0:raw(1),value:decimal@8:raw(16)});IntList:System.Collections.Generic.List<System.Nullable<int>>:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)})")]
pub struct NullableSlotRuns {
    pub long_array: Option<Vec<NullableSlot<i64>>>,
    pub decimal_array: Option<Vec<NullableSlot<Decimal>>>,
    pub int_list: Option<Vec<NullableSlot<i32>>>,
}

/// A raw struct holding nullables: a `T?` field is its slot there (`Option<T>`: the presence, zeros up to `T`'s
/// alignment, then `T`), a `NinoNullable<T>` its memory.
#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x1C1AA5B4; deferrable=false; members=raw(56){Id:int@0:raw(4),Total:System.Nullable<long>@8:raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)},Price:System.Nullable<decimal>@24:raw(24){hasValue:bool@0:raw(1),value:decimal@8:raw(16)},Count:Nino.Core.NinoNullable<int>@48:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}}")]
pub struct RawOptional {
    pub id: i32,
    pub total: Option<i64>,
    pub price: Option<Decimal>,
    pub count: NinoNullable<i32>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x0F7CD49F; deferrable=true; members=One:Conformance.RawOptional:raw(56){Id:int@0:raw(4),Total:System.Nullable<long>@8:raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)},Price:System.Nullable<decimal>@24:raw(24){hasValue:bool@0:raw(1),value:decimal@8:raw(16)},Count:Nino.Core.NinoNullable<int>@48:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}};Array:Conformance.RawOptional[]:seq(raw(56){Id:int@0:raw(4),Total:System.Nullable<long>@8:raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)},Price:System.Nullable<decimal>@24:raw(24){hasValue:bool@0:raw(1),value:decimal@8:raw(16)},Count:Nino.Core.NinoNullable<int>@48:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}});List:System.Collections.Generic.List<Conformance.RawOptional>:seq(raw(56){Id:int@0:raw(4),Total:System.Nullable<long>@8:raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)},Price:System.Nullable<decimal>@24:raw(24){hasValue:bool@0:raw(1),value:decimal@8:raw(16)},Count:Nino.Core.NinoNullable<int>@48:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}});Maybe:System.Nullable<Conformance.RawOptional>:nullable(raw(56){Id:int@0:raw(4),Total:System.Nullable<long>@8:raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)},Price:System.Nullable<decimal>@24:raw(24){hasValue:bool@0:raw(1),value:decimal@8:raw(16)},Count:Nino.Core.NinoNullable<int>@48:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}})")]
pub struct RawOptionals {
    pub one: RawOptional,
    pub array: Option<Vec<RawOptional>>,
    pub list: Option<Vec<RawOptional>>,
    pub maybe: Option<RawOptional>,
}

/// Runs of `NinoNullable<T>` of a `T` as large as its alignment: the bytes of the `T?` runs (`Vec<NullableSlot<T>>`).
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x97EFBB53; deferrable=true; members=LongArray:Nino.Core.NinoNullable<long>[]:seq(raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)});LongList:System.Collections.Generic.List<Nino.Core.NinoNullable<long>>:seq(raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)});IntArray:Nino.Core.NinoNullable<int>[]:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)});ByteList:System.Collections.Generic.List<Nino.Core.NinoNullable<byte>>:seq(raw(2){hasValue:bool@0:raw(1),value:byte@1:raw(1)})")]
pub struct NinoNullableRuns {
    pub long_array: Option<Vec<NinoNullable<i64>>>,
    pub long_list: Option<Vec<NinoNullable<i64>>>,
    pub int_array: Option<Vec<NinoNullable<i32>>>,
    pub byte_list: Option<Vec<NinoNullable<u8>>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xFECE6DDB; deferrable=true; members=Ints:int[]:seq(raw(4));IntList:System.Collections.Generic.List<int>:seq(raw(4));IntSet:System.Collections.Generic.HashSet<int>:seq(raw(4));Longs:long[]:seq(raw(8));Doubles:double[]:seq(raw(8));Bools:bool[]:seq(raw(1));Chars:char[]:seq(raw(2));Strings:System.Collections.Generic.List<string>:seq(string);StringSet:System.Collections.Generic.HashSet<string>:seq(string);Points:Conformance.Point[]:seq(type(Conformance.Point));PointList:System.Collections.Generic.List<Conformance.Point>:seq(type(Conformance.Point));IntMap:System.Collections.Generic.Dictionary<int, int>:map(raw(4),raw(4));StringMap:System.Collections.Generic.Dictionary<string, string>:map(string,string);PointMap:System.Collections.Generic.Dictionary<string, Conformance.Point>:map(string,type(Conformance.Point));ListMap:System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<string>>:map(raw(4),seq(string));SortedInts:System.Collections.Generic.SortedDictionary<int, string>:map(raw(4),string);SortedStrings:System.Collections.Generic.SortedDictionary<string, int>:map(string,raw(4));Nested:System.Collections.Generic.List<System.Collections.Generic.List<int>>:seq(seq(raw(4)));Jagged:int[][]:seq(seq(raw(4)));Grid:int[,]:grid(2,raw(4));StringGrid:string[,]:grid(2,string)")]
pub struct Collections {
    pub ints: Option<Vec<i32>>,
    pub int_list: Option<Vec<i32>>,
    pub int_set: Option<IndexSet<i32>>,
    pub longs: Option<Vec<i64>>,
    pub doubles: Option<Vec<f64>>,
    pub bools: Option<Vec<bool>>,
    pub chars: Option<Vec<u16>>,
    pub strings: Option<Vec<Option<String>>>,
    pub string_set: Option<IndexSet<Option<String>>>,
    pub points: Option<Vec<Option<Box<Point>>>>,
    pub point_list: Option<Vec<Option<Box<Point>>>>,
    pub int_map: Option<IndexMap<i32, i32>>,
    pub string_map: Option<IndexMap<String, Option<String>>>,
    pub point_map: Option<IndexMap<String, Option<Box<Point>>>>,
    pub list_map: Option<IndexMap<i32, Option<Vec<Option<String>>>>>,
    pub sorted_ints: Option<IndexMap<i32, Option<String>>>,
    pub sorted_strings: Option<IndexMap<String, i32>>,
    pub nested: Option<Vec<Option<Vec<i32>>>>,
    pub jagged: Option<Vec<Option<Vec<i32>>>>,
    pub grid: Option<Grid<i32, 2>>,
    pub string_grid: Option<Grid<Option<String>, 2>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x0C95741B; deferrable=true; members=")]
pub struct Empty {}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xF6777155; deferrable=true; members=Class:Conformance.Empty:type(Conformance.Empty);Struct:Conformance.EmptyStruct:raw;Structs:Conformance.EmptyStruct[]:seq(raw);Classes:System.Collections.Generic.List<Conformance.Empty>:seq(type(Conformance.Empty))")]
pub struct Empties {
    pub class: Option<Box<Empty>>,
    pub r#struct: EmptyStruct,
    pub structs: Option<Vec<EmptyStruct>>,
    pub classes: Option<Vec<Option<Box<Empty>>>>,
}

// ------------------------------------------------------------------ version tolerance

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=VersionTolerant; header=Presence; trackReferences=false; raw=false; id=0x1DBD9212; deferrable=true; members=A:int:raw(4);B:string:string")]
pub struct TolerantV1 {
    pub a: i32,
    pub b: Option<String>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=VersionTolerant; header=Presence; trackReferences=false; raw=false; id=0xF7BB17A9; deferrable=true; members=A:int:raw(4);B:string:string;C:long:raw(8);D:System.Collections.Generic.List<int>:seq(raw(4))")]
pub struct TolerantV2 {
    pub a: i32,
    pub b: Option<String>,
    pub c: i64,
    pub d: Option<Vec<i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=VersionTolerant; header=Presence; trackReferences=false; raw=false; id=0x85A223A0; deferrable=true; members=")]
pub struct TolerantEmpty {}

/// Not sealed: written behind its type id even as itself.
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=VersionTolerant; header=TypeId; trackReferences=false; raw=false; id=0x9536FE88; deferrable=true; members=A:int:raw(4)")]
pub struct TolerantBase {
    pub a: i32,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=VersionTolerant; header=Presence; trackReferences=false; raw=false; id=0x6B83150B; deferrable=true; members=A:int:raw(4);B:int:raw(4)")]
pub struct TolerantLeaf {
    pub a: i32,
    pub b: i32,
}

/// A `TolerantBase` slot: the base or its subtype.
#[derive(Debug, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
pub enum TolerantBaseRef {
    Base(Box<TolerantBase>),
    Leaf(Box<TolerantLeaf>),
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x2DA994ED; deferrable=true; members=First:Conformance.TolerantV1:type(Conformance.TolerantV1);Polymorphic:Conformance.TolerantBase:type(Conformance.TolerantBase);Empty:Conformance.TolerantEmpty:type(Conformance.TolerantEmpty);After:int:raw(4)")]
pub struct TolerantHolder {
    pub first: Option<Box<TolerantV1>>,
    pub polymorphic: Option<TolerantBaseRef>,
    pub empty: Option<Box<TolerantEmpty>>,
    pub after: i32,
}

// ------------------------------------------------------------------ keyed

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Keyed; header=Presence; trackReferences=false; raw=false; id=0x8F865207; deferrable=true; members=Health:int:raw(4):key=0x99A16761;Name:string:string:key=0x3085B3E2;Items:System.Collections.Generic.List<int>:seq(raw(4)):key=0xDCA8A053;Score:long:raw(8):key=0x044AB14D")]
pub struct KeyedV1 {
    pub health: i32,
    pub name: Option<String>,
    pub items: Option<Vec<i32>>,
    pub score: i64,
}

/// KeyedV1 reordered, Health renamed to Hp (its old key read too), Items removed, Level added.
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Keyed; header=Presence; trackReferences=false; raw=false; id=0x1D7EE2CC; deferrable=true; members=Score:long:raw(8):key=0x044AB14D;Name:string:string:key=0x3085B3E2;Hp:int:raw(4):key=0xA17135AD:former=0x99A16761;Level:int:raw(4):key=0xEAA8149B")]
pub struct KeyedV2 {
    pub score: i64,
    pub name: Option<String>,
    #[nino(former = "Health")]
    pub hp: i32,
    pub level: i32,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Keyed; header=None; trackReferences=false; raw=false; id=0x64822AB7; deferrable=false; members=A:int:raw(4):key=0x6AD58324;B:double:raw(8):key=0xDCDCF25F")]
pub struct KeyedStruct {
    pub a: i32,
    pub b: f64,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x7FBDA208; deferrable=true; members=Keyed:Conformance.KeyedV1:type(Conformance.KeyedV1);Struct:Conformance.KeyedStruct:type(Conformance.KeyedStruct);Array:Conformance.KeyedV1[]:seq(type(Conformance.KeyedV1))")]
pub struct KeyedHolder {
    pub keyed: Option<Box<KeyedV1>>,
    pub r#struct: KeyedStruct,
    pub array: Option<Vec<Option<Box<KeyedV1>>>>,
}

// ------------------------------------------------------------------ deep nesting

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x8147BA33; deferrable=true; members=Value:int:raw(4);Next:Conformance.Chain:type(Conformance.Chain)")]
pub struct Chain {
    pub value: i32,
    pub next: Option<Box<Chain>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=VersionTolerant; header=Presence; trackReferences=false; raw=false; id=0x18DAD008; deferrable=true; members=Value:int:raw(4);Next:Conformance.TolerantChain:type(Conformance.TolerantChain)")]
pub struct TolerantChain {
    pub value: i32,
    pub next: Option<Box<TolerantChain>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Keyed; header=Presence; trackReferences=false; raw=false; id=0xCBFD8A55; deferrable=true; members=Value:int:raw(4):key=0xC373233E;Next:Conformance.KeyedChain:type(Conformance.KeyedChain):key=0xC9A6113A")]
pub struct KeyedChain {
    pub value: i32,
    pub next: Option<Box<KeyedChain>>,
}

/// A record: built by its constructor in .NET, so never deferred.
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x20F10406; deferrable=false; members=Value:int:raw(4);Next:Conformance.RecordChain:type(Conformance.RecordChain)")]
pub struct RecordChain {
    pub value: i32,
    pub next: Option<Box<RecordChain>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=VersionTolerant; header=Presence; trackReferences=false; raw=false; id=0xF7F6B6D3; deferrable=true; members=Name:string:string;Chain:Conformance.Chain:type(Conformance.Chain);After:int:raw(4)")]
pub struct TolerantRoot {
    pub name: Option<String>,
    pub chain: Option<Box<Chain>>,
    pub after: i32,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x760566C0; deferrable=true; members=Value:int:raw(4);Children:System.Collections.Generic.List<Conformance.TreeNode>:seq(type(Conformance.TreeNode))")]
pub struct TreeNode {
    pub value: i32,
    pub children: Option<Vec<Option<Box<TreeNode>>>>,
}

/// A class in a grid of itself.
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
pub struct Cave {
    pub id: i32,
    pub rooms: Option<Grid<Option<Box<Cave>>, 2>>,
}

/// The abstract `Link`: one of its sealed subtypes, by type id.
#[derive(Debug, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
pub enum LinkRef {
    Red(Box<RedLink>),
    Blue(Box<BlueLink>),
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x9F90173D; deferrable=true; members=Value:int:raw(4);Next:Conformance.Link:type(Conformance.Link)")]
pub struct RedLink {
    pub value: i32,
    pub next: Option<LinkRef>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xA9C583C8; deferrable=true; members=Value:int:raw(4);Next:Conformance.Link:type(Conformance.Link);Note:string:string")]
pub struct BlueLink {
    pub value: i32,
    pub next: Option<LinkRef>,
    pub note: Option<String>,
}

// ------------------------------------------------------------------ the malicious cases' roots

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x694D6EF8; deferrable=true; members=Values:int[]:seq(raw(4))")]
pub struct IntArray {
    pub values: Option<Vec<i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xCECF34D2; deferrable=true; members=Values:System.Collections.Generic.List<long>:seq(raw(8))")]
pub struct LongList {
    pub values: Option<Vec<i64>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x1805EDC3; deferrable=true; members=Values:Conformance.Padded[]:seq(raw(16){A:byte@0:raw(1),B:long@8:raw(8)})")]
pub struct PaddedArray {
    pub values: Option<Vec<Padded>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x30796D4D; deferrable=true; members=Values:System.Collections.Generic.List<string>:seq(string)")]
pub struct StringList {
    pub values: Option<Vec<Option<String>>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x2EA152CC; deferrable=true; members=Values:System.Collections.Generic.List<Conformance.Point>:seq(type(Conformance.Point))")]
pub struct PointList {
    pub values: Option<Vec<Option<Box<Point>>>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xEE43CD01; deferrable=true; members=Values:byte[]:seq(raw(1))")]
pub struct ByteArray {
    pub values: Option<Vec<u8>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xD32CFD85; deferrable=true; members=Values:System.Collections.Generic.Dictionary<int, int>:map(raw(4),raw(4))")]
pub struct IntMap {
    pub values: Option<IndexMap<i32, i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x4B1A1F3B; deferrable=true; members=Values:System.Collections.Generic.Dictionary<string, int>:map(string,raw(4))")]
pub struct StringMap {
    pub values: Option<IndexMap<String, i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xAA98C54B; deferrable=true; members=Values:System.Collections.Generic.HashSet<int>:seq(raw(4))")]
pub struct IntSet {
    pub values: Option<IndexSet<i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x73FC2C95; deferrable=true; members=Values:System.Collections.Generic.HashSet<string>:seq(string)")]
pub struct StringSet {
    pub values: Option<IndexSet<Option<String>>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x3F694A3D; deferrable=true; members=Values:System.Collections.Generic.SortedDictionary<int, int>:map(raw(4),raw(4))")]
pub struct SortedMap {
    pub values: Option<IndexMap<i32, i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xF8F3033A; deferrable=true; members=Values:int[,]:grid(2,raw(4))")]
pub struct GridValue {
    pub values: Option<Grid<i32, 2>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x825A7C6C; deferrable=true; members=Value:string:string")]
pub struct TextValue {
    pub value: Option<String>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x49EFED16; deferrable=true; members=Value:string:utf8")]
pub struct Utf8Value {
    #[nino(utf8)]
    pub value: Option<String>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x65FCB927; deferrable=true; members=Value:bool:raw(1)")]
pub struct BoolValue {
    pub value: bool,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x2C38911D; deferrable=true; members=Values:bool[]:seq(raw(1))")]
pub struct BoolArray {
    pub values: Option<Vec<bool>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x3E8CF8A3; deferrable=true; members=Value:System.Nullable<int>:nullable(raw(4))")]
pub struct MaybeInt {
    pub value: Option<i32>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x436A69B2; deferrable=true; members=Values:System.Nullable<int>[]:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)})")]
pub struct MaybeIntArray {
    pub values: Option<Vec<NullableSlot<i32>>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x8BFF9D91; deferrable=true; members=Values:System.Collections.Generic.HashSet<System.Nullable<int>>:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)})")]
pub struct MaybeIntSet {
    pub values: Option<IndexSet<NullableSlot<i32>>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x35C70BDB; deferrable=true; members=Values:System.Collections.Generic.HashSet<System.Half>:seq(raw(2))")]
pub struct HalfSet {
    pub values: Option<IndexSet<Half>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xB5D3B331; deferrable=true; members=Values:System.Collections.Generic.HashSet<System.Nullable<System.Half>>:seq(raw(4){hasValue:bool@0:raw(1),value:System.Half@2:raw(2)})")]
pub struct MaybeHalfSet {
    pub values: Option<IndexSet<NullableSlot<Half>>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x5EA91935; deferrable=true; members=Values:System.Collections.Generic.Dictionary<System.Half, int>:map(raw(2),raw(4))")]
pub struct HalfMap {
    pub values: Option<IndexMap<Half, i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x4A124661; deferrable=true; members=Values:System.Collections.Generic.HashSet<System.DateTime>:seq(raw(8))")]
pub struct DateTimeSet {
    pub values: Option<IndexSet<DateTime>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x7EA6791B; deferrable=true; members=Values:System.Collections.Generic.HashSet<System.Nullable<System.DateTime>>:seq(raw(16){hasValue:bool@0:raw(1),value:System.DateTime@8:raw(8)})")]
pub struct MaybeDateTimeSet {
    pub values: Option<IndexSet<NullableSlot<DateTime>>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x9DFD54AF; deferrable=true; members=Values:System.Collections.Generic.Dictionary<System.DateTime, int>:map(raw(8),raw(4))")]
pub struct DateTimeMap {
    pub values: Option<IndexMap<DateTime, i32>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xCA7112FB; deferrable=true; members=Values:System.Nullable<int>[,]:grid(2,raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)})")]
pub struct MaybeIntGrid {
    pub values: Option<Grid<NullableSlot<i32>, 2>>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xA6B6AFE2; deferrable=true; members=Value:System.Numerics.BigInteger:bigint")]
pub struct BigSlot {
    pub value: BigInteger,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x9D692494; deferrable=true; members=Value:System.Version:version")]
pub struct VersionSlot {
    pub value: Option<Version>,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct ThreeInts {
    pub item: [i32; 3],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct OneLong {
    pub item: [i64; 1],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct TwoPadded {
    pub item: [Padded; 2],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct TwoThrees {
    pub item: [ThreeInts; 2],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct Flagged {
    pub id: i16,
    pub on: bool,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct ThreeFlagged {
    pub item: [Flagged; 3],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct ThreeMaybe {
    pub item: [Option<i32>; 3],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct TwoPrices {
    pub item: [Decimal; 2],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct TwoKinds {
    pub item: [u8; 2],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x20125FBD; deferrable=false; members=raw(7){A:int@0:raw(4)}", size = 7)]
pub struct Seven {
    pub a: i32,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x110A5802; deferrable=false; members=raw(40){Item:Conformance.Seven@0:raw(7){A:int@0:raw(4)}*5}", size = 40)]
pub struct FiveSevens {
    pub item: [Seven; 5],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x9AF26487; deferrable=false; members=raw(16){Item:float@0:raw(4)*4}")]
pub struct Quad {
    pub item: [f32; 4],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x5DB12B13; deferrable=false; members=raw(20){Before:byte@0:raw(1),Values:Conformance.ThreeInts@4:raw(12){Item:int@0:raw(4)*3},After:int@16:raw(4)}")]
pub struct HoldsInline {
    pub before: u8,
    pub values: ThreeInts,
    pub after: i32,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x289F720D; deferrable=true; members=Ints:Conformance.ThreeInts:raw(12){Item:int@0:raw(4)*3};One:Conformance.OneLong:raw(8){Item:long@0:raw(8)*1};Padded:Conformance.TwoPadded:raw(32){Item:Conformance.Padded@0:raw(16){A:byte@0:raw(1),B:long@8:raw(8)}*2};Nested:Conformance.TwoThrees:raw(24){Item:Conformance.ThreeInts@0:raw(12){Item:int@0:raw(4)*3}*2};Flagged:Conformance.ThreeFlagged:raw(12){Item:Conformance.Flagged@0:raw(4){Id:short@0:raw(2),On:bool@2:raw(1)}*3};Maybe:Conformance.ThreeMaybe:raw(24){Item:System.Nullable<int>@0:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}*3};Prices:Conformance.TwoPrices:raw(32){Item:decimal@0:raw(16)*2};Kinds:Conformance.TwoKinds:raw(2){Item:Conformance.EU8@0:raw(1)*2};Sevens:Conformance.FiveSevens:raw(40){Item:Conformance.Seven@0:raw(7){A:int@0:raw(4)}*5};Quad:Conformance.Quad:raw(16){Item:float@0:raw(4)*4};Holds:Conformance.HoldsInline:raw(20){Before:byte@0:raw(1),Values:Conformance.ThreeInts@4:raw(12){Item:int@0:raw(4)*3},After:int@16:raw(4)};IntsArray:Conformance.ThreeInts[]:seq(raw(12){Item:int@0:raw(4)*3});FlaggedArray:Conformance.ThreeFlagged[]:seq(raw(12){Item:Conformance.Flagged@0:raw(4){Id:short@0:raw(2),On:bool@2:raw(1)}*3});PaddedList:System.Collections.Generic.List<Conformance.TwoPadded>:seq(raw(32){Item:Conformance.Padded@0:raw(16){A:byte@0:raw(1),B:long@8:raw(8)}*2});Quads:Conformance.Quad[]:seq(raw(16){Item:float@0:raw(4)*4});HoldsList:System.Collections.Generic.List<Conformance.HoldsInline>:seq(raw(20){Before:byte@0:raw(1),Values:Conformance.ThreeInts@4:raw(12){Item:int@0:raw(4)*3},After:int@16:raw(4)});MaybeArray:System.Nullable<Conformance.ThreeInts>[]:seq(raw(16){hasValue:bool@0:raw(1),value:Conformance.ThreeInts@4:raw(12){Item:int@0:raw(4)*3}});ByKey:System.Collections.Generic.Dictionary<int, Conformance.HoldsInline>:map(raw(4),raw(20){Before:byte@0:raw(1),Values:Conformance.ThreeInts@4:raw(12){Item:int@0:raw(4)*3},After:int@16:raw(4)})")]
pub struct InlineArrays {
    pub ints: ThreeInts,
    pub one: OneLong,
    pub padded: TwoPadded,
    pub nested: TwoThrees,
    pub flagged: ThreeFlagged,
    pub maybe: ThreeMaybe,
    pub prices: TwoPrices,
    pub kinds: TwoKinds,
    pub sevens: FiveSevens,
    pub quad: Quad,
    pub holds: HoldsInline,
    pub ints_array: Option<Vec<ThreeInts>>,
    pub flagged_array: Option<Vec<ThreeFlagged>>,
    pub padded_list: Option<Vec<TwoPadded>>,
    pub quads: Option<Vec<Quad>>,
    pub holds_list: Option<Vec<HoldsInline>>,
    pub maybe_array: Option<Vec<NullableSlot<ThreeInts>>>,
    pub by_key: Option<IndexMap<i32, HoldsInline>>,
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x883D0CC9; deferrable=false; members=raw(24){Before:byte@0:raw(1),Values:short@2:raw(2)*3,Flags:bool@8:raw(1)*2,After:long@16:raw(8)}")]
pub struct HoldsBuffers {
    pub before: u8,
    pub values: [i16; 3],
    pub flags: [bool; 2],
    pub after: i64,
}

#[derive(Debug, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct LongBuffers {
    /// Four C# chars.
    pub text: [u16; 4],
    /// Longer than the 32 values `Default` and serde take.
    #[cfg_attr(feature = "serde", serde(with = "nino::serde_array"))]
    pub hash: [u8; 80],
    pub weights: [f64; 2],
}

#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "raw")]
pub struct HoldsBoth {
    pub tag: u8,
    pub buffers: HoldsBuffers,
    pub inline: HoldsInline,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=false; id=0x51F80B89; deferrable=false; members=Id:byte:raw(1);Values:short:raw(2)*3;Name:string:string;Flags:bool:raw(1)*2")]
pub struct BufferedLabel {
    pub id: u8,
    pub values: [i16; 3],
    pub name: Option<String>,
    pub flags: [bool; 2],
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Keyed; header=None; trackReferences=false; raw=false; id=0x1DC7A67B; deferrable=false; members=Values:int:raw(4)*3:key=0xBDA62C95;Name:string:string:key=0x3085B3E2")]
pub struct KeyedBuffers {
    pub values: [i32; 3],
    pub name: Option<String>,
}

#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x251FF91B; deferrable=true; members=Raw:Conformance.HoldsBuffers:raw(24){Before:byte@0:raw(1),Values:short@2:raw(2)*3,Flags:bool@8:raw(1)*2,After:long@16:raw(8)};Long:Conformance.LongBuffers:raw(104){Text:char@0:raw(2)*4,Hash:byte@8:raw(1)*80,Weights:double@88:raw(8)*2};Both:Conformance.HoldsBoth:raw(56){Tag:byte@0:raw(1),Buffers:Conformance.HoldsBuffers@8:raw(24){Before:byte@0:raw(1),Values:short@2:raw(2)*3,Flags:bool@8:raw(1)*2,After:long@16:raw(8)},Inline:Conformance.HoldsInline@32:raw(20){Before:byte@0:raw(1),Values:Conformance.ThreeInts@4:raw(12){Item:int@0:raw(4)*3},After:int@16:raw(4)}};Label:Conformance.BufferedLabel:type(Conformance.BufferedLabel);Keyed:Conformance.KeyedBuffers:type(Conformance.KeyedBuffers);RawArray:Conformance.HoldsBuffers[]:seq(raw(24){Before:byte@0:raw(1),Values:short@2:raw(2)*3,Flags:bool@8:raw(1)*2,After:long@16:raw(8)});LongList:System.Collections.Generic.List<Conformance.LongBuffers>:seq(raw(104){Text:char@0:raw(2)*4,Hash:byte@8:raw(1)*80,Weights:double@88:raw(8)*2});Labels:Conformance.BufferedLabel[]:seq(type(Conformance.BufferedLabel));KeyedList:System.Collections.Generic.List<Conformance.KeyedBuffers>:seq(type(Conformance.KeyedBuffers))")]
pub struct FixedBuffers {
    pub raw: HoldsBuffers,
    pub long: LongBuffers,
    pub both: HoldsBoth,
    pub label: BufferedLabel,
    pub keyed: KeyedBuffers,
    pub raw_array: Option<Vec<HoldsBuffers>>,
    pub long_list: Option<Vec<LongBuffers>>,
    pub labels: Option<Vec<BufferedLabel>>,
    pub keyed_list: Option<Vec<KeyedBuffers>>,
}

}

impl Default for LongBuffers {
    fn default() -> Self {
        Self { text: [0; 4], hash: [0; 80], weights: [0.0; 2] }
    }
}

// ---------------------------------------------------------------------------------------------- the test

/// What a case's type is read as.
trait Case {
    fn run(&self, bytes: &[u8]) -> Option<Result<Vec<u8>, nino::Error>>;
}

struct As<T>(std::marker::PhantomData<T>);

impl<T: NinoRead + NinoWrite> Case for As<T> {
    fn run(&self, bytes: &[u8]) -> Option<Result<Vec<u8>, nino::Error>> {
        Some(nino::deserialize_exact::<T>(bytes).and_then(|v| nino::serialize(&v)))
    }
}

fn of<T: NinoRead + NinoWrite + 'static>() -> Box<dyn Case> {
    Box::new(As::<T>(std::marker::PhantomData))
}

fn case_type(name: &str) -> Option<Box<dyn Case>> {
    Some(match name {
        "Conformance.Integers" => of::<Option<Box<Integers>>>(),
        "Conformance.Floats" => of::<Option<Box<Floats>>>(),
        "Conformance.Scalars" => of::<Option<Box<Scalars>>>(),
        "Conformance.Dates" => of::<Option<Box<Dates>>>(),
        "Conformance.Enums" => of::<Option<Box<Enums>>>(),
        "Conformance.BigValues" => of::<Option<Box<BigValues>>>(),
        "Conformance.Strings" => of::<Option<Box<Strings>>>(),
        "Conformance.StringCollections" => of::<Option<Box<StringCollections>>>(),
        "Conformance.Bytes" => of::<Option<Box<Bytes>>>(),
        "Conformance.Outer" => of::<Option<Box<Outer>>>(),
        "Conformance.Structs" => of::<Option<Box<Structs>>>(),
        "Conformance.Nullables" => of::<Option<Box<Nullables>>>(),
        "Conformance.NullableSlotRuns" => of::<Option<Box<NullableSlotRuns>>>(),
        "Conformance.NullableSequences" => of::<Option<Box<NullableSequences>>>(),
        "Conformance.NinoNullables" => of::<Option<Box<NinoNullables>>>(),
        "Conformance.NinoNullableRuns" => of::<Option<Box<NinoNullableRuns>>>(),
        "Conformance.RawOptional" => of::<RawOptional>(),
        "Conformance.RawOptionals" => of::<Option<Box<RawOptionals>>>(),
        "Conformance.Collections" => of::<Option<Box<Collections>>>(),
        "Conformance.Empties" => of::<Option<Box<Empties>>>(),
        "Conformance.TolerantV1" => of::<Option<Box<TolerantV1>>>(),
        "Conformance.TolerantV2" => of::<Option<Box<TolerantV2>>>(),
        "Conformance.TolerantHolder" => of::<Option<Box<TolerantHolder>>>(),
        "Conformance.KeyedV1" => of::<Option<Box<KeyedV1>>>(),
        "Conformance.KeyedV2" => of::<Option<Box<KeyedV2>>>(),
        "Conformance.KeyedHolder" => of::<Option<Box<KeyedHolder>>>(),
        "Conformance.Chain" => of::<Option<Box<Chain>>>(),
        "Conformance.TolerantChain" => of::<Option<Box<TolerantChain>>>(),
        "Conformance.KeyedChain" => of::<Option<Box<KeyedChain>>>(),
        "Conformance.RecordChain" => of::<Option<Box<RecordChain>>>(),
        "Conformance.TolerantRoot" => of::<Option<Box<TolerantRoot>>>(),
        "Conformance.TreeNode" => of::<Option<Box<TreeNode>>>(),
        "Conformance.Link" => of::<Option<LinkRef>>(),
        "Conformance.Targets.IntArray" => of::<Option<Box<IntArray>>>(),
        "Conformance.Targets.LongList" => of::<Option<Box<LongList>>>(),
        "Conformance.Targets.PaddedArray" => of::<Option<Box<PaddedArray>>>(),
        "Conformance.Targets.StringList" => of::<Option<Box<StringList>>>(),
        "Conformance.Targets.PointList" => of::<Option<Box<PointList>>>(),
        "Conformance.Targets.ByteArray" => of::<Option<Box<ByteArray>>>(),
        "Conformance.Targets.IntMap" => of::<Option<Box<IntMap>>>(),
        "Conformance.Targets.StringMap" => of::<Option<Box<StringMap>>>(),
        "Conformance.Targets.IntSet" => of::<Option<Box<IntSet>>>(),
        "Conformance.Targets.StringSet" => of::<Option<Box<StringSet>>>(),
        "Conformance.Targets.SortedMap" => of::<Option<Box<SortedMap>>>(),
        "Conformance.Targets.Grid" => of::<Option<Box<GridValue>>>(),
        "Conformance.Targets.TextValue" => of::<Option<Box<TextValue>>>(),
        "Conformance.Targets.Utf8Value" => of::<Option<Box<Utf8Value>>>(),
        "Conformance.Targets.BoolValue" => of::<Option<Box<BoolValue>>>(),
        "Conformance.Targets.BoolArray" => of::<Option<Box<BoolArray>>>(),
        "Conformance.Targets.MaybeInt" => of::<Option<Box<MaybeInt>>>(),
        "Conformance.Targets.MaybeIntArray" => of::<Option<Box<MaybeIntArray>>>(),
        "Conformance.Targets.MaybeIntSet" => of::<Option<Box<MaybeIntSet>>>(),
        "Conformance.Targets.HalfSet" => of::<Option<Box<HalfSet>>>(),
        "Conformance.Targets.MaybeHalfSet" => of::<Option<Box<MaybeHalfSet>>>(),
        "Conformance.Targets.HalfMap" => of::<Option<Box<HalfMap>>>(),
        "Conformance.Targets.DateTimeSet" => of::<Option<Box<DateTimeSet>>>(),
        "Conformance.Targets.MaybeDateTimeSet" => of::<Option<Box<MaybeDateTimeSet>>>(),
        "Conformance.Targets.DateTimeMap" => of::<Option<Box<DateTimeMap>>>(),
        "Conformance.Targets.MaybeIntGrid" => of::<Option<Box<MaybeIntGrid>>>(),
        "Conformance.Targets.BigSlot" => of::<Option<Box<BigSlot>>>(),
        "Conformance.Targets.VersionSlot" => of::<Option<Box<VersionSlot>>>(),
        "Conformance.Quad" => of::<Quad>(),
        "Conformance.HoldsInline" => of::<HoldsInline>(),
        "Conformance.InlineArrays" => of::<Option<Box<InlineArrays>>>(),
        "Conformance.HoldsBuffers" => of::<HoldsBuffers>(),
        "Conformance.BufferedLabel" => of::<BufferedLabel>(),
        "Conformance.KeyedBuffers" => of::<KeyedBuffers>(),
        "Conformance.FixedBuffers" => of::<Option<Box<FixedBuffers>>>(),
        _ => return None,
    })
}

fn corpus() -> Option<PathBuf> {
    if let Ok(dir) = std::env::var("NINO_CORPUS") {
        return Some(PathBuf::from(dir));
    }
    let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/conformance/corpus");
    dir.join("index.json").exists().then_some(dir)
}

fn json(path: &Path) -> serde_json::Value {
    let text = std::fs::read_to_string(path).unwrap();
    let mut de = serde_json::Deserializer::from_str(&text);
    de.disable_recursion_limit();
    serde::Deserialize::deserialize(&mut de).unwrap()
}

fn unhex(s: &str) -> Vec<u8> {
    (0..s.len()).step_by(2).map(|i| u8::from_str_radix(&s[i..i + 2], 16).unwrap()).collect()
}

fn run() {
    let Some(dir) = corpus() else {
        assert!(std::env::var("NINO_CORPUS_REQUIRED").as_deref() != Ok("1"), "no corpus");
        eprintln!("derive: no corpus (set NINO_CORPUS); skipped");
        return;
    };
    let index = json(&dir.join("index.json"));
    let (mut failures, mut valid, mut malicious, mut prefixes) = (Vec::new(), 0, 0, 0);
    let mut types = std::collections::BTreeSet::new();
    for group in ["valid", "malicious"] {
        for name in index[group].as_array().unwrap() {
            let name = name.as_str().unwrap();
            let case = json(&dir.join(format!("{group}/{name}.json")));
            let Some(codec) = case_type(case["type"].as_str().unwrap()) else { continue };
            types.insert(case["type"].as_str().unwrap().to_string());
            let bytes = std::fs::read(dir.join(format!("{group}/{name}.bin"))).unwrap();
            let result = codec.run(&bytes).unwrap();
            if group == "valid" {
                let expected =
                    if case["roundTrip"] == true { bytes.clone() } else { unhex(case["reencoded"].as_str().unwrap()) };
                match result {
                    Ok(written) if written == expected => valid += 1,
                    Ok(_) => failures.push(format!("{name}: written back differently")),
                    Err(e) => failures.push(format!("{name}: {e:?}")),
                }
            } else if result.is_ok() && case["expected"] != "error-or-value" {
                failures.push(format!("{name}: accepted"));
            } else {
                malicious += 1;
            }
        }
    }
    for entry in json(&dir.join("malicious/truncations.json"))["cases"].as_array().unwrap() {
        let Some(codec) = case_type(entry["type"].as_str().unwrap()) else { continue };
        let name = entry["case"].as_str().unwrap();
        let bytes = std::fs::read(dir.join(format!("valid/{name}.bin"))).unwrap();
        for n in 0..bytes.len() {
            if codec.run(&bytes[..n]).unwrap().is_ok() {
                failures.push(format!("{name}: prefix of {n} bytes accepted"));
                break;
            }
            prefixes += 1;
        }
    }
    eprintln!("derive: {} types, {valid} valid and {malicious} malicious cases, {prefixes} prefixes", types.len());
    assert!(valid > 0, "no valid case ran");
    assert!(failures.is_empty(), "{} failures:\n{}", failures.len(), failures.join("\n"));
}

#[test]
fn derived_codecs_read_the_corpus() {
    std::thread::Builder::new().stack_size(256 << 20).spawn(run).unwrap().join().unwrap();
}

#[test]
fn derived_values() {
    let outer = Outer {
        name: Some("o".into()),
        point: Some(Box::new(Point { x: 1, y: 2 })),
        middle: Some(Box::new(Middle { first: None, second: None, inner: None })),
    };
    let bytes = nino::serialize(&Some(Box::new(outer.clone()))).unwrap();
    assert_eq!(nino::deserialize_exact::<Option<Box<Outer>>>(&bytes).unwrap().as_deref(), Some(&outer));
    // A version-1 keyed payload read as version 2: Health is read into Hp.
    let v1 = KeyedV1 { health: 7, name: Some("n".into()), items: Some(vec![1]), score: 9 };
    let v2: Option<Box<KeyedV2>> = nino::deserialize_exact(&nino::serialize(&Some(Box::new(v1))).unwrap()).unwrap();
    assert_eq!(v2.as_deref(), Some(&KeyedV2 { score: 9, name: Some("n".into()), hp: 7, level: 0 }));
    // Raw structs: the canonical layout, padding included.
    assert_eq!(<Padded as nino::Raw>::SIZE, 16);
    assert_eq!(<Packed as nino::Raw>::SIZE, 11);
    assert_eq!(<Nested as nino::Raw>::SIZE, 32);
    assert_eq!(nino::serialize(&Padded { a: 1, b: 2 }).unwrap(), [1, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0]);
    let mut bad = nino::serialize(&Padded { a: 1, b: 2 }).unwrap();
    bad[3] = 1;
    assert!(nino::deserialize::<Padded>(&bad).is_err());
    // Padding inside a member is checked by the member (bytes 1 and 7), the tail past Flag by Nested (26, 31).
    let nested = Nested { inner: Padded { a: 1, b: 2 }, position: Vec2 { x: 1.0, y: 2.0 }, kind: 3, flag: true };
    let good = nino::serialize(&nested).unwrap();
    assert_eq!(nino::deserialize_exact::<Nested>(&good).unwrap(), nested);
    for at in [1, 7, 26, 31] {
        let mut bad = good.clone();
        bad[at] = 1;
        assert!(nino::deserialize::<Nested>(&bad).is_err(), "padding byte {at}");
    }
    // A packed struct has no padding: every byte is a member's.
    let packed = Packed { a: 0xFF, b: -1, c: -1 };
    let bytes = nino::serialize(&packed).unwrap();
    assert_eq!(bytes, [0xFF; 11]);
    assert_eq!(nino::deserialize_exact::<Packed>(&bytes).unwrap(), packed);
    // A deep chain through the derive: deferred like the generated codecs.
    let mut chain = None;
    for v in (1..=1000).rev() {
        chain = Some(Box::new(TolerantChain { value: v, next: chain }));
    }
    let bytes = nino::serialize(&chain).unwrap();
    let back: Option<Box<TolerantChain>> = nino::deserialize_exact(&bytes).unwrap();
    assert_eq!(nino::serialize(&back).unwrap(), bytes);
    std::mem::forget(back);
    std::mem::forget(chain);
}

/// A struct that holds itself through a class that is never deferred: both count (spec §9.9).
#[derive(Debug, Default, NinoRead, NinoWrite)]
#[nino(kind = "struct")]
struct Link {
    value: i32,
    next: Option<Box<Coupling>>,
}

#[derive(Debug, Default, NinoRead, NinoWrite)]
#[nino(deferrable = false)]
struct Coupling {
    link: Link,
}

/// A struct of a fixed size, which cannot hold itself, below the class.
#[derive(Debug, Default, NinoRead, NinoWrite)]
#[nino(deferrable = false)]
struct Weights {
    pair: Pair,
    next: Option<Box<Weights>>,
}

#[derive(Debug, Default, NinoRead, NinoWrite)]
#[nino(kind = "struct")]
struct Pair {
    a: i32,
    b: i32,
}

#[test]
fn structs_count_towards_the_depth_limit() {
    fn links(n: usize) -> Link {
        (1..n).fold(Link::default(), |link, _| Link { value: 1, next: Some(Box::new(Coupling { link })) })
    }
    // Two a level: 256 links with 255 classes between them are 511, one more of each 513.
    let bytes = nino::serialize(&links(256)).unwrap();
    assert!(nino::deserialize_exact::<Link>(&bytes).is_ok());
    assert_eq!(nino::serialize(&links(257)).unwrap_err().kind(), nino::ErrorKind::TooDeep);
    let deeper = [&[1u8, 0, 0, 0, 1][..], &bytes].concat();
    assert_eq!(nino::deserialize_exact::<Link>(&deeper).unwrap_err().kind(), nino::ErrorKind::TooDeep);

    let weights = |n| (1..n).fold(Weights::default(), |w, _| Weights { next: Some(Box::new(w)), ..Default::default() });
    let bytes = nino::serialize(&Some(Box::new(weights(512)))).unwrap();
    assert!(nino::deserialize_exact::<Option<Box<Weights>>>(&bytes).is_ok());
}

// The structs of .NET's SelfNestingCollectionTests that hold themselves through a collection, a nullable or each other,
// with the layouts .NET publishes. That they compile is half the test: a constant defined through itself does not.

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(
    layout = "format=VersionTolerant; header=None; trackReferences=false; raw=false; deferrable=false; id=0x3CD3CDD2; members=Items:Nino.UnitTests.SelfArrayStruct[]:seq(type(Nino.UnitTests.SelfArrayStruct))"
)]
struct SelfArrayStruct {
    items: Option<Vec<SelfArrayStruct>>,
}

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(
    layout = "format=VersionTolerant; header=None; trackReferences=false; raw=false; deferrable=false; id=0xBA99F6BF; members=Items:System.Collections.Generic.Dictionary<int, Nino.UnitTests.SelfMapStruct>:map(raw(4),type(Nino.UnitTests.SelfMapStruct))"
)]
struct SelfMapStruct {
    items: Option<IndexMap<i32, Self>>,
}

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(
    layout = "format=VersionTolerant; header=None; trackReferences=false; raw=false; deferrable=false; id=0xA26A3BBA; members=Items:System.Collections.Generic.List<System.Nullable<Nino.UnitTests.SelfNullableStruct>>:seq(nullable(type(Nino.UnitTests.SelfNullableStruct)))"
)]
struct SelfNullableStruct {
    items: Option<Vec<Option<SelfNullableStruct>>>,
}

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(
    layout = "format=VersionTolerant; header=None; trackReferences=false; raw=false; deferrable=false; id=0xE3B038EF; members=Items:System.Collections.Generic.List<Nino.UnitTests.SelfPairB>:seq(type(Nino.UnitTests.SelfPairB))"
)]
struct SelfPairA {
    items: Option<Vec<SelfPairB>>,
}

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(
    layout = "format=VersionTolerant; header=None; trackReferences=false; raw=false; deferrable=false; id=0x71A8EFF4; members=Items:System.Collections.Generic.List<Nino.UnitTests.SelfPairA>:seq(type(Nino.UnitTests.SelfPairA))"
)]
struct SelfPairB {
    items: Option<Vec<SelfPairA>>,
}

#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(
    layout = "format=VersionTolerant; header=Presence; trackReferences=false; raw=false; deferrable=true; id=0x8C8EFBBB; members=Struct:Nino.UnitTests.SelfArrayStruct:type(Nino.UnitTests.SelfArrayStruct);Maybe:System.Nullable<Nino.UnitTests.SelfArrayStruct>:nullable(type(Nino.UnitTests.SelfArrayStruct))"
)]
struct SelfStructHolder {
    #[nino(name = "Struct")]
    item: SelfArrayStruct,
    maybe: Option<SelfArrayStruct>,
}

/// Positional, so that the fewest bytes and the fixed size come from the members too; on the heap, with no collection.
#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(kind = "struct")]
struct Chained {
    value: i32,
    next: Option<Box<Chained>>,
}

/// Generic: its parameter is bounded, not the member that holds it.
#[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
#[nino(kind = "struct")]
struct Fork<T: Default> {
    value: T,
    forks: Vec<Fork<T>>,
}

/// Holds itself and a class whose bodies are deferred.
#[derive(Debug, Default, NinoRead, NinoWrite)]
#[nino(kind = "struct")]
struct Branch {
    branches: Vec<Branch>,
    chain: Option<Box<TolerantChain>>,
}

/// The same through another struct, which a derive cannot look into.
#[derive(Debug, Default, NinoRead, NinoWrite)]
#[nino(kind = "struct")]
struct Bough {
    twigs: Vec<Twig>,
}

#[derive(Debug, Default, NinoRead, NinoWrite)]
#[nino(kind = "struct")]
struct Twig {
    boughs: Vec<Bough>,
    chain: Option<Box<TolerantChain>>,
}

// A struct that holds only itself defers nothing, and the lists of it need not look.
const _: () = assert!(!<SelfArrayStruct as NinoRead>::MAY_DEFER && !<SelfMapStruct as NinoRead>::MAY_DEFER);
const _: () = assert!(!<SelfNullableStruct as NinoRead>::MAY_DEFER && !<Chained as NinoRead>::MAY_DEFER);
const _: () = assert!(!<Fork<i32> as NinoRead>::MAY_DEFER && <Fork<Option<Box<TolerantChain>>> as NinoRead>::MAY_DEFER);
const _: () = assert!(<Branch as NinoRead>::MAY_DEFER && <Bough as NinoRead>::MAY_DEFER);

#[test]
fn structs_that_hold_themselves_have_dotnets_bytes() {
    fn same<T: NinoRead + NinoWrite + PartialEq + std::fmt::Debug>(value: T, hex: &str) {
        let bytes = nino::serialize(&value).unwrap();
        assert_eq!(bytes.iter().map(|b| format!("{b:02X}")).collect::<String>(), hex);
        assert_eq!(nino::deserialize_exact::<T>(&bytes).unwrap(), value);
    }
    let array = |items| SelfArrayStruct { items: Some(items) };
    let map = |value| SelfMapStruct { items: Some([(7, value)].into_iter().collect()) };
    let once = array(vec![SelfArrayStruct::default()]);
    same(array(vec![once.clone()]), "14000000010000000C0000000100000004000000FFFFFFFF");
    same(map(map(SelfMapStruct::default())), "1C000000010000000700000010000000010000000700000004000000FFFFFFFF");
    let inner = SelfNullableStruct { items: Some(vec![Some(SelfNullableStruct::default()), None]) };
    same(
        SelfNullableStruct { items: Some(vec![Some(inner), None]) },
        "1800000002000000010E000000020000000104000000FFFFFFFF0000",
    );
    same(
        SelfPairA { items: Some(vec![SelfPairB { items: Some(vec![SelfPairA::default()]) }]) },
        "14000000010000000C0000000100000004000000FFFFFFFF",
    );
    same(
        Some(Box::new(SelfStructHolder { item: once.clone(), maybe: Some(once) })),
        "01210000000C0000000100000004000000FFFFFFFF010C0000000100000004000000FFFFFFFF",
    );
    same(Some(Box::new(SelfStructHolder::default())), "010900000004000000FFFFFFFF00");
    same(Chained { value: 1, next: Some(Box::new(Chained { value: 2, next: None })) }, "01000000010200000000");
    same(Fork { value: 1u8, forks: vec![Fork { value: 2, forks: vec![] }] }, "01010000000200000000");
}

/// Each level wraps the value once more: the last one .NET reads and writes, and the next.
#[test]
fn structs_that_hold_themselves_end_at_the_depth_limit() {
    fn ends_after<T: NinoRead + NinoWrite + Default + PartialEq>(levels: usize, wrap: fn(T) -> T) -> Vec<u8> {
        let last = (0..levels).fold(T::default(), |value, _| wrap(value));
        let bytes = nino::serialize(&last).unwrap();
        assert!(nino::deserialize_exact::<T>(&bytes).unwrap() == last);
        assert_eq!(nino::serialize(&wrap(last)).unwrap_err().kind(), nino::ErrorKind::TooDeep);
        bytes
    }
    fn run() {
        let bytes = ends_after(511, |v| SelfArrayStruct { items: Some(vec![v]) });
        // One more around it: the size of its body, one item.
        let size = u32::try_from(bytes.len() + 4).unwrap();
        let deeper = [&size.to_le_bytes()[..], &1i32.to_le_bytes(), &bytes].concat();
        let refused = nino::deserialize_exact::<SelfArrayStruct>(&deeper).unwrap_err();
        assert_eq!(refused.kind(), nino::ErrorKind::TooDeep);

        ends_after(511, |v| SelfMapStruct { items: Some([(7, v)].into_iter().collect()) });
        ends_after(511, |v| SelfNullableStruct { items: Some(vec![Some(v)]) });
        ends_after(255, |v| SelfPairA { items: Some(vec![SelfPairB { items: Some(vec![v]) }]) });
        ends_after(511, |v| Chained { value: 1, next: Some(Box::new(v)) });
        ends_after(511, |v| Fork { value: 1, forks: vec![v] });
    }
    std::thread::Builder::new().stack_size(256 << 20).spawn(run).unwrap().join().unwrap();
}

#[test]
fn structs_that_hold_themselves_get_their_deferred_bodies() {
    fn same<T: NinoRead + NinoWrite>(value: T) {
        let bytes = nino::serialize(&value).unwrap();
        let mut back: T = nino::deserialize_exact(&bytes).unwrap();
        assert_eq!(nino::serialize(&back).unwrap(), bytes);
        nino::deserialize_into(&bytes, &mut back).unwrap();
        assert_eq!(nino::serialize(&back).unwrap(), bytes);
    }
    fn run() {
        // Past the 128 bodies read inline, beside siblings that hold none.
        let chain = |n| (1..=n).rev().fold(None, |next, value| Some(Box::new(TolerantChain { value, next })));
        let mut branch = Branch { branches: vec![], chain: chain(200) };
        let mut bough = Bough::default();
        for _ in 0..50 {
            let beside = Branch { branches: vec![], chain: chain(2) };
            branch = Branch { branches: vec![Branch::default(), branch, beside], chain: chain(3) };
            let twig = Twig { boughs: vec![Bough::default(), bough], chain: chain(200) };
            bough = Bough { twigs: vec![Twig::default(), twig] };
        }
        same(branch);
        same(bough);
    }
    std::thread::Builder::new().stack_size(256 << 20).spawn(run).unwrap().join().unwrap();
}

#[test]
fn grids_hold_deferred_bodies() {
    // Bodies past the inline depth are put into the grid's elements after it is built, each beside its siblings.
    let mut cave = None;
    for id in (1..=400).rev() {
        let row = vec![None, cave, Some(Box::new(Cave { id: -id, rooms: None }))];
        cave = Some(Box::new(Cave { id, rooms: Grid::new([1, 3], row) }));
    }
    let bytes = nino::serialize(&cave).unwrap();
    let mut back: Option<Box<Cave>> = nino::deserialize_exact(&bytes).unwrap();
    assert_eq!(nino::serialize(&back).unwrap(), bytes);
    nino::deserialize_into(&bytes, &mut back).unwrap();
    assert_eq!(nino::serialize(&back).unwrap(), bytes);
}

#[test]
fn derived_read_into() {
    fn addr<T>(b: &Option<Box<T>>) -> *const T {
        &**b.as_ref().unwrap()
    }
    // Nested objects are read into in place; a null in the data clears the slot, an object where the slot is empty
    // is created.
    let mut outer = Outer {
        name: Some("old".into()),
        point: Some(Box::new(Point { x: 9, y: 9 })),
        middle: Some(Box::new(Middle { first: None, second: Some(Box::new(Point { x: 5, y: 5 })), inner: None })),
    };
    let (point, middle) = (addr(&outer.point), addr(&outer.middle));
    let data = Outer {
        name: Some("new".into()),
        point: Some(Box::new(Point { x: 1, y: 2 })),
        middle: Some(Box::new(Middle {
            first: Some(Box::new(Point { x: 3, y: 4 })),
            second: None,
            inner: Some(Box::new(Inner { value: 7, text: None, point: None })),
        })),
    };
    let bytes = nino::serialize(&data).unwrap();
    nino::deserialize_into(&bytes, &mut outer).unwrap();
    assert_eq!(outer, data);
    assert_eq!(addr(&outer.point), point);
    assert_eq!(addr(&outer.middle), middle);

    // A Vec's elements are read into by index and its buffer kept; extra elements are dropped.
    let list = |n: i32| PointList { values: Some((0..n).map(|i| Some(Box::new(Point { x: i, y: -i }))).collect()) };
    let mut target = list(8);
    let (buffer, first) = (target.values.as_ref().unwrap().as_ptr(), addr(&target.values.as_ref().unwrap()[0]));
    nino::deserialize_into(&nino::serialize(&list(3)).unwrap(), &mut target).unwrap();
    assert_eq!(target, list(3));
    assert_eq!(target.values.as_ref().unwrap().as_ptr(), buffer);
    assert_eq!(addr(&target.values.as_ref().unwrap()[0]), first);
    let mut ints = IntArray { values: Some(Vec::with_capacity(64)) };
    let buffer = ints.values.as_ref().unwrap().as_ptr();
    nino::deserialize_into(&nino::serialize(&IntArray { values: Some(vec![1, 2, 3]) }).unwrap(), &mut ints).unwrap();
    assert_eq!(ints.values.as_deref(), Some(&[1, 2, 3][..]));
    assert_eq!(ints.values.as_ref().unwrap().as_ptr(), buffer);

    // A map is cleared, then filled: no entry of the old value survives.
    let mut map = IntMap { values: Some([(1, 1), (2, 2), (3, 3)].into_iter().collect()) };
    let data = IntMap { values: Some([(4, 40), (2, 20)].into_iter().collect()) };
    nino::deserialize_into(&nino::serialize(&data).unwrap(), &mut map).unwrap();
    assert_eq!(map, data);

    // A polymorphic slot is read into only when the data holds the same type; another type replaces it.
    let mut link = RedLink { value: 0, next: Some(LinkRef::Red(Box::new(RedLink { value: 1, next: None }))) };
    let red = match &link.next {
        Some(LinkRef::Red(r)) => &**r as *const RedLink,
        _ => unreachable!(),
    };
    let same = RedLink { value: 2, next: Some(LinkRef::Red(Box::new(RedLink { value: 3, next: None }))) };
    nino::deserialize_into(&nino::serialize(&same).unwrap(), &mut link).unwrap();
    assert_eq!(link, same);
    assert!(matches!(&link.next, Some(LinkRef::Red(r)) if std::ptr::eq(&**r, red)));
    let other = RedLink {
        value: 4,
        next: Some(LinkRef::Blue(Box::new(BlueLink { value: 5, next: None, note: Some("b".into()) }))),
    };
    nino::deserialize_into(&nino::serialize(&other).unwrap(), &mut link).unwrap();
    assert_eq!(link, other);

    // Hostile input: an error, and the target is still a value (the members read before the error are the new ones,
    // the rest as they were) that can be written and read into again.
    let good = nino::serialize(&data_outer()).unwrap();
    for n in 0..good.len() {
        let mut target = data_outer();
        target.name = Some("x".into());
        assert!(nino::deserialize_into(&good[..n], &mut target).is_err(), "prefix {n}");
        nino::serialize(&target).unwrap();
        nino::deserialize_into(&good, &mut target).unwrap();
        assert_eq!(target, data_outer());
    }

    // Deep chains: bodies past the inline depth are deferred and replace what the target held there.
    let chain = |n: i32, base: i32| {
        let mut c = None;
        for v in (1..=n).rev() {
            c = Some(Box::new(TolerantChain { value: v + base, next: c }));
        }
        c
    };
    let data = chain(400, 0);
    let mut target = chain(300, 1000);
    nino::deserialize_into(&nino::serialize(&data).unwrap(), &mut target).unwrap();
    assert_eq!(nino::serialize(&target).unwrap(), nino::serialize(&data).unwrap());
    std::mem::forget(target);
    std::mem::forget(data);
}

fn data_outer() -> Outer {
    Outer {
        name: Some("name".into()),
        point: Some(Box::new(Point { x: 1, y: 2 })),
        middle: Some(Box::new(Middle {
            first: Some(Box::new(Point { x: 3, y: 4 })),
            second: None,
            inner: Some(Box::new(Inner { value: 7, text: Some("t".into()), point: None })),
        })),
    }
}

#[cfg(feature = "serde")]
#[test]
fn serde_names() {
    let v = TolerantHolder { first: None, polymorphic: None, empty: None, after: 3 };
    let text = serde_json::to_string(&v).unwrap();
    assert_eq!(text, r#"{"first":null,"polymorphic":null,"empty":null,"after":3}"#);
    let k = KeyedStruct { a: 1, b: 2.5 };
    let back: KeyedStruct = serde_json::from_str(&serde_json::to_string(&k).unwrap()).unwrap();
    assert_eq!(back, k);
    let s = StringCollections { utf8_a: Some("x".into()), ..Default::default() };
    assert!(serde_json::to_string(&s).unwrap().contains(r#""utf8A":"x""#));
}

/// A plain struct whose members are all fixed-size: a list of it is one block.
#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "struct")]
pub struct FixedPlain {
    pub id: i64,
    pub flag: bool,
    pub rune: nino::Rune,
    pub pair: (i16, bool),
    pub vec: Vec2,
}

/// Generic, with a skipped field (left at its default on read).
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "struct")]
pub struct FixedGeneric<T: Default> {
    pub value: T,
    #[nino(skip)]
    pub note: String,
    pub count: u8,
}

/// A plain struct with a member written as UTF-8.
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "struct")]
pub struct VariablePlain {
    pub id: i32,
    #[nino(utf8)]
    pub name: String,
}

/// Fixed-size members, but version-tolerant: its body has a size header, so it is not fixed-size.
#[derive(Debug, Default, Clone, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(kind = "struct", format = "version_tolerant")]
pub struct TolerantFixed {
    pub id: i32,
}

#[test]
fn plain_fixed_structs() {
    // 8 + 1 + 4 + (2 + 1) + 8 (a raw struct) bytes.
    assert_eq!(<FixedPlain as NinoRead>::FIXED_SIZE, 24);
    assert_eq!(<FixedPlain as NinoWrite>::FIXED_SIZE, 24);
    assert_eq!(<FixedGeneric<i32> as NinoRead>::FIXED_SIZE, 5);
    assert_eq!(<FixedGeneric<String> as NinoRead>::FIXED_SIZE, 0);
    assert_eq!(<VariablePlain as NinoRead>::FIXED_SIZE, 0);
    assert_eq!(<VariablePlain as NinoWrite>::FIXED_SIZE, 0);
    assert_eq!(<TolerantFixed as NinoRead>::FIXED_SIZE, 0);
    assert_eq!(<TolerantFixed as NinoWrite>::FIXED_SIZE, 0);

    let value = |i: i32| FixedPlain {
        id: i64::from(i) * -7919,
        flag: i % 3 == 0,
        rune: nino::Rune(char::from_u32(0x1F600 + i as u32).unwrap()),
        pair: (i as i16, i % 2 == 0),
        vec: Vec2 { x: i as f32, y: -0.5 },
    };
    for n in [0, 1, 2, 7, 33, 300] {
        let list: Vec<FixedPlain> = (0..n).map(value).collect();
        let bytes = nino::serialize(&list).unwrap();
        // The block writes what each element writes on its own, after the length.
        let mut each = n.to_le_bytes().to_vec();
        for v in &list {
            each.extend(nino::serialize(v).unwrap());
        }
        assert_eq!(bytes, each, "{n}");
        assert_eq!(bytes.len(), 4 + 24 * n as usize);
        assert_eq!(nino::deserialize_exact::<Vec<FixedPlain>>(&bytes).unwrap(), list, "{n}");
        // Every truncation fails.
        for cut in 0..bytes.len() {
            assert!(nino::deserialize::<Vec<FixedPlain>>(&bytes[..cut]).is_err(), "{n} cut at {cut}");
        }
        if n == 0 {
            continue;
        }
        // A bad bool (the struct's own and the tuple's) or rune in the last element.
        let last = 4 + 24 * (n as usize - 1);
        for (at, bad, kind) in [
            (8, 2u8, nino::ErrorKind::InvalidBool),
            (15, 0xFF, nino::ErrorKind::InvalidBool),
            (12, 0x11, nino::ErrorKind::InvalidChar),
        ] {
            let mut b = bytes.clone();
            b[last + at] = bad;
            let e = nino::deserialize::<Vec<FixedPlain>>(&b).unwrap_err();
            assert_eq!(e.kind(), kind, "{n} byte {at}");
        }
    }
    // A surrogate is not a rune.
    let mut b = nino::serialize(&vec![value(1)]).unwrap();
    b[4 + 9..4 + 13].copy_from_slice(&0xD800u32.to_le_bytes());
    assert_eq!(nino::deserialize::<Vec<FixedPlain>>(&b).unwrap_err().kind(), nino::ErrorKind::InvalidChar);
    // A count past the bytes left is rejected before anything is allocated.
    let mut b = i32::MAX.to_le_bytes().to_vec();
    b.extend([0u8; 24]);
    assert!(nino::deserialize::<Vec<FixedPlain>>(&b).is_err());

    // The skipped field stays at its default; the generic one round-trips.
    let g = vec![FixedGeneric { value: -5i32, note: "skipped".into(), count: 9 }; 3];
    let bytes = nino::serialize(&g).unwrap();
    assert_eq!(bytes.len(), 4 + 5 * 3);
    let back = nino::deserialize_exact::<Vec<FixedGeneric<i32>>>(&bytes).unwrap();
    assert!(back.iter().all(|v| *v == FixedGeneric { value: -5, note: String::new(), count: 9 }));
    // A map of fixed-size keys and values takes the same path.
    let map: std::collections::HashMap<i32, FixedGeneric<i32>> =
        (0..50).map(|i| (i, FixedGeneric { value: i * 3, note: String::new(), count: i as u8 })).collect();
    let bytes = nino::serialize(&map).unwrap();
    assert_eq!(nino::deserialize_exact::<std::collections::HashMap<i32, FixedGeneric<i32>>>(&bytes).unwrap(), map);
}

/// A raw struct whose last field ends in a count, which is that field's own and not this one's.
#[derive(Debug, Default, Clone, Copy, PartialEq, nino::NinoRead, nino::NinoWrite)]
#[nino(
    layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x00000001; deferrable=false; members=raw(16){Id:int@0:raw(4),Values:Conformance.ThreeInts@4:raw(12){Item:int@0:raw(4)*3}}"
)]
struct EndsInAnArray {
    id: i32,
    values: ThreeInts,
}

#[test]
fn arrays_are_their_values() {
    let value = EndsInAnArray { id: 1, values: ThreeInts { item: [2, 3, 4] } };
    let bytes = nino::serialize(&value).unwrap();
    assert_eq!(bytes, [1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 4, 0, 0, 0]);
    assert_eq!(nino::deserialize_exact::<EndsInAnArray>(&bytes).unwrap(), value);
    // No length on its own either, and no fewer values than the type has.
    assert_eq!(nino::serialize(&[7i16, 8]).unwrap(), [7, 0, 8, 0]);
    assert_eq!(nino::deserialize_exact::<[i16; 2]>(&[7, 0, 8, 0]).unwrap(), [7, 8]);
    assert!(nino::deserialize::<[i16; 3]>(&[7, 0, 8, 0]).is_err());

    // Padding is checked in every element (3 bytes at 4, 11, ...) and past the last one (35 to 39).
    let good = nino::serialize(&FiveSevens { item: [Seven { a: -1 }; 5] }).unwrap();
    assert_eq!(good.len(), 40);
    for at in [4, 11, 18, 25, 32, 34, 35, 39] {
        let mut bad = good.clone();
        bad[at] = 1;
        assert!(nino::deserialize::<FiveSevens>(&bad).is_err(), "padding byte {at}");
    }
}

/// Arrays past the 32 values serde takes itself: a sequence of exactly as many values.
#[test]
#[cfg(feature = "serde")]
fn long_arrays_through_serde() {
    let mut long = LongBuffers { text: [65; 4], ..Default::default() };
    long.hash[79] = 9;
    let text = serde_json::to_string(&long).unwrap();
    assert_eq!(serde_json::from_str::<LongBuffers>(&text).unwrap(), long);
    let short = text.replace("0,9]", "9]");
    assert_ne!(short, text);
    let error = serde_json::from_str::<LongBuffers>(&short).unwrap_err().to_string();
    assert!(error.contains("an array of 79 values, not 80"), "{error}");
}

#[test]
fn utf8_members_take_one_byte_at_least() {
    // A string written as UTF-8 may be its header alone, or two bytes and its text: 7 bytes an element here, so a
    // minimum of 4 bytes for the string rejected the list's length.
    assert_eq!(<VariablePlain as NinoRead>::MIN_SIZE, 5);
    let v = vec![VariablePlain { id: 1, name: "a".into() }, VariablePlain { id: 2, name: String::new() }];
    let bytes = nino::serialize(&v).unwrap();
    assert_eq!(bytes.len(), 4 + 7 + 5);
    assert_eq!(nino::deserialize_exact::<Vec<VariablePlain>>(&bytes).unwrap(), v);
}

/// The types of a caller's `macro_rules!`: a field's type comes as an identifier, a token tree, a path, or a `$t:ty`,
/// which the macro wraps in an invisible group. Each is the type written by hand beside it.
mod in_a_macro {
    use nino::{Guid, NinoRead, NinoWrite};

    macro_rules! types {
        (
            $class:ident { $utf8:ident: $string:ty, $optional:ident: $option:ty, $list:ident: $vec:ty }
            $raw:ident { $wide:ty }
            $keyed:ident($id:literal) { $tree:tt, $path:path, $key:literal, $member:ident }
            $base:ident { $($variant:ident: $held:ty),* }
        ) => {
            #[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
            #[nino(format = "version_tolerant")]
            pub struct $class {
                pub id: i32,
                #[nino(utf8)]
                pub $utf8: $string,
                #[nino(utf8)]
                pub $optional: $option,
                pub $list: $vec,
                pub nested: Option<Vec<$vec>>,
            }

            #[derive(Debug, Default, Clone, Copy, PartialEq, NinoRead, NinoWrite)]
            #[nino(kind = "raw")]
            pub struct $raw {
                pub a: u8,
                pub b: $wide,
            }

            #[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
            #[nino(format = "keyed", id = $id)]
            pub struct $keyed {
                pub tree: $tree,
                #[nino(key = $key)]
                pub path: $path,
                pub raw: $raw,
                pub $member: Vec<$raw>,
            }

            #[derive(Debug, Clone, PartialEq, NinoRead, NinoWrite)]
            pub enum $base {
                $($variant($held)),*
            }
        };
    }

    types! {
        Class { text: String, maybe: Option<String>, list: Vec<i32> }
        Raw { [i16; 3] }
        Keyed("Macro.Keyed") { (i32, i64), nino::Guid, "Key", raws }
        Base { Boxed: Box<Keyed> }
    }

    mod by_hand {
        use super::*;

        #[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
        #[nino(format = "version_tolerant")]
        pub struct Class {
            pub id: i32,
            #[nino(utf8)]
            pub text: String,
            #[nino(utf8)]
            pub maybe: Option<String>,
            pub list: Vec<i32>,
            pub nested: Option<Vec<Vec<i32>>>,
        }

        #[derive(Debug, Default, Clone, Copy, PartialEq, NinoRead, NinoWrite)]
        #[nino(kind = "raw")]
        pub struct Raw {
            pub a: u8,
            pub b: [i16; 3],
        }

        #[derive(Debug, Default, Clone, PartialEq, NinoRead, NinoWrite)]
        #[nino(format = "keyed", id = "Macro.Keyed")]
        pub struct Keyed {
            pub tree: (i32, i64),
            #[nino(key = "Key")]
            pub path: Guid,
            pub raw: Raw,
            pub raws: Vec<Raw>,
        }

        #[derive(Debug, Clone, PartialEq, NinoRead, NinoWrite)]
        pub enum Base {
            Boxed(Box<Keyed>),
        }
    }

    macro_rules! check {
        ($value:expr, $twin:expr, $ty:ty) => {{
            let value: $ty = $value;
            let bytes = nino::serialize(&value).unwrap();
            assert_eq!(bytes, nino::serialize(&$twin).unwrap());
            assert_eq!(nino::deserialize_exact::<$ty>(&bytes).unwrap(), value);
        }};
    }

    #[test]
    fn types_written_by_a_macro_are_those_written_by_hand() {
        macro_rules! class {
            ($($m:ident)::*) => {
                $($m)::* { id: 1, text: "h\u{e9}".into(), maybe: Some("x".into()), list: vec![2, 3], nested: Some(vec![vec![4], vec![]]) }
            };
        }
        check!(class!(Class), class!(by_hand::Class), Class);

        macro_rules! base {
            ($base:path, $keyed:path, $raw:path) => {{
                use $keyed as K;
                use $raw as R;
                let raw = R { a: 5, b: [6, 7, 8] };
                let path = Guid([9; 16]);
                $base(Box::new(K { tree: (10, 11), path, raw, raws: vec![raw, raw] }))
            }};
        }
        check!(base!(Base::Boxed, Keyed, Raw), base!(by_hand::Base::Boxed, by_hand::Keyed, by_hand::Raw), Base);
    }
}
