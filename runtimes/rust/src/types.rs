//! The .NET value types Nino writes, as plain Rust types that keep their exact bits (so a value read and written
//! again gives the same bytes). Optional features convert them to `uuid`, `rust_decimal`, `chrono` and
//! `num-bigint` types (see `convert.rs`).

use core::fmt;

use crate::error::{Error, ErrorKind, Result};
use crate::reader::Reader;
use crate::traits::{NinoRead, NinoWrite};
use crate::writer::Writer;
use crate::Step;

/// Implements [`NinoRead`]/[`NinoWrite`] for a fixed-size value through `decode`/`encode` on its bytes.
macro_rules! fixed {
    ($t:ty, $n:literal) => {
        impl NinoRead for $t {
            const MIN_SIZE: usize = $n;
            const FIXED_SIZE: usize = $n;

            #[inline]
            fn decode_fixed(bytes: &[u8]) -> Result<Self> {
                bytes.first_chunk::<$n>().ok_or_else(Error::end).and_then(Self::decode)
            }

            #[inline]
            fn read(r: &mut Reader<'_>) -> Result<Self> {
                Self::decode(&r.array::<$n>()?)
            }

            /// Each element converted (a copy, mostly) and checked in one pass with no early exit, a vector at a time
            /// where the compiler can (`bad`: 0 only for valid values, and for all but a few at the edge of the
            /// range). When one fails, the block is decoded one value at a time, which reports the first
            /// invalid.
            #[inline]
            fn read_many(r: &mut Reader<'_>, count: usize) -> Result<Vec<Self>> {
                let size = count.checked_mul($n).ok_or_else(Error::too_large)?;
                let capacity = r.capacity::<Self>(count);
                let bytes = r.take(size)?;
                let chunks = bytes.as_chunks::<$n>().0;
                if capacity < count {
                    return crate::impls::grow_fixed(chunks.iter(), capacity, Self::decode);
                }
                let mut bad = 0;
                let values = chunks
                    .iter()
                    .map(|c| {
                        bad |= Self::bad(c);
                        Self::wire(c)
                    })
                    .collect();
                if bad != 0 {
                    return decode_each(chunks, Self::decode);
                }
                Ok(values)
            }
        }

        impl NinoWrite for $t {
            const FIXED_SIZE: usize = $n;

            #[inline]
            fn encode_fixed(&self, out: &mut [u8]) {
                if let Some(dst) = out.first_chunk_mut::<$n>() {
                    store_words(dst, &self.encode());
                }
            }

            #[inline]
            fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
                w.array(self.encode());
                Ok(())
            }

            #[inline]
            fn write_many<'a>(values: &'a [Self], w: &mut Writer<'a>) -> Result<()> {
                w.encoded(values, |v| v.encode());
                Ok(())
            }

            #[inline]
            fn write_counted<'a>(values: &'a [Self], w: &mut Writer<'a>) -> Result<()> {
                w.counted(values, |v| v.encode())
            }
        }

        impl Raw for $t {
            const SIZE: usize = $n;
            const ALIGN: usize = Self::CANONICAL_ALIGN;

            #[inline]
            fn decode_raw(bytes: &[u8]) -> Result<Self> {
                bytes.first_chunk::<$n>().ok_or_else(|| Error::end()).and_then(Self::decode)
            }

            #[inline]
            fn encode_raw(&self, out: &mut [u8]) {
                if let Some(dst) = out.first_chunk_mut::<$n>() {
                    store_words(dst, &self.encode());
                }
            }
        }
    };
}

/// Copies `bytes` to `dst` eight bytes at a time. `dst` is mostly a part of [`crate::simd::extend_fixed`]'s buffer on
/// the stack, which the compiler drops only when every store into it is a register's width: a `Guid` stored as one
/// 16-byte copy at offset 4 of a `Guid?` slot stayed in memory, and the copy out of the buffer, split at other
/// offsets, waited for that store on every element.
#[inline(always)]
fn store_words<const N: usize>(dst: &mut [u8; N], bytes: &[u8; N]) {
    for (d, s) in dst.chunks_mut(8).zip(bytes.chunks(8)) {
        d.copy_from_slice(s);
    }
}

/// `chunks` decoded one by one (a block whose quick test failed).
#[cold]
#[inline(never)]
fn decode_each<T, const N: usize>(chunks: &[[u8; N]], decode: fn(&[u8; N]) -> Result<T>) -> Result<Vec<T>> {
    crate::simd::decode_block(chunks.iter(), decode)
}

/// A value copied as raw bytes in the canonical layout (the specification, 5): what a sequence of `T?` of it holds in
/// slots of a fixed size ([`NullableSlot`]). Generated raw structs implement it too.
pub trait Raw: Sized + 'static {
    /// Its size in the canonical layout.
    const SIZE: usize;
    /// Its alignment in the canonical layout.
    const ALIGN: usize;
    /// Reads it from the first [`Raw::SIZE`] bytes of `bytes`.
    fn decode_raw(bytes: &[u8]) -> Result<Self>;
    /// Writes it into the first [`Raw::SIZE`] bytes of `out` (zeroed by the caller: padding stays 0).
    fn encode_raw(&self, out: &mut [u8]);
}

macro_rules! raw_number {
    ($($t:ty, $n:literal, $align:literal;)*) => {$(
        impl Raw for $t {
            const SIZE: usize = $n;
            const ALIGN: usize = $align;

            #[inline]
            fn decode_raw(bytes: &[u8]) -> Result<Self> {
                bytes.first_chunk::<$n>().map(|b| <$t>::from_le_bytes(*b)).ok_or_else(|| Error::end())
            }

            #[inline]
            fn encode_raw(&self, out: &mut [u8]) {
                if let Some(dst) = out.first_chunk_mut::<$n>() {
                    *dst = self.to_le_bytes();
                }
            }
        }
    )*};
}

raw_number! {
    u8, 1, 1; i8, 1, 1; u16, 2, 2; i16, 2, 2; u32, 4, 4; i32, 4, 4; u64, 8, 8; i64, 8, 8;
    f32, 4, 4; f64, 8, 8; u128, 16, 16; i128, 16, 16;
}

impl Raw for bool {
    const SIZE: usize = 1;
    const ALIGN: usize = 1;

    fn decode_raw(bytes: &[u8]) -> Result<Self> {
        match bytes.first() {
            Some(0) => Ok(false),
            Some(1) => Ok(true),
            Some(&b) => Err(Error::new(ErrorKind::InvalidBool, i32::from(b))),
            None => Err(Error::end()),
        }
    }

    fn encode_raw(&self, out: &mut [u8]) {
        if let Some(b) = out.first_mut() {
            *b = u8::from(*self);
        }
    }
}

// ---------------------------------------------------------------------- decimal

/// `System.Decimal`, as its 16 wire bytes: `flags` (scale in bits 16-23, sign in bit 31), the high 32 bits and the
/// low 64 bits of the 96-bit integer. The value is `(-1)^sign * (hi * 2^64 + lo) / 10^scale`.
// `repr(C)`: the fields in wire order, so a block of them is read as one copy.
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub struct Decimal {
    pub flags: i32,
    pub hi: u32,
    pub lo: u64,
}

impl Decimal {
    /// 0 when `b` holds a decimal [`Decimal::decode`] accepts: the bits other than the scale (16-23) and the sign,
    /// and a carry into bit 24 from adding 255 - 28 to a scale past 28. No compare, no branch: a block of them is
    /// checked a vector at a time.
    #[inline]
    fn bad(b: &[u8; 16]) -> u32 {
        let flags = u128::from_le_bytes(*b) as u32;
        (flags & 0x7F00_FFFF) | ((flags & 0x00FF_0000).wrapping_add((255 - 28) << 16) & 0x0100_0000)
    }

    /// The decimal `b` holds, unchecked.
    #[inline]
    fn wire(b: &[u8; 16]) -> Self {
        let v = u128::from_le_bytes(*b);
        Self { flags: v as i32, hi: (v >> 32) as u32, lo: (v >> 64) as u64 }
    }

    const CANONICAL_ALIGN: usize = 8;

    /// A decimal of `mantissa` (below 2^96) / 10^`scale` (at most 28), negative if `negative`.
    pub fn new(mantissa: u128, scale: u8, negative: bool) -> Result<Self> {
        if mantissa >> 96 != 0 || scale > 28 {
            return Err(Error::of(ErrorKind::InvalidDecimal));
        }
        let sign = if negative { i32::MIN } else { 0 };
        Ok(Self { flags: (i32::from(scale) << 16) | sign, hi: (mantissa >> 64) as u32, lo: mantissa as u64 })
    }

    /// The 96-bit integer.
    pub fn mantissa(&self) -> u128 {
        (u128::from(self.hi) << 64) | u128::from(self.lo)
    }

    /// The power of ten the integer is divided by.
    pub fn scale(&self) -> u8 {
        (self.flags >> 16) as u8
    }

    pub fn is_negative(&self) -> bool {
        self.flags < 0
    }

    /// Whether the flags are those .NET produces (scale at most 28, other bits zero).
    pub fn is_valid(&self) -> bool {
        self.flags & 0x7F00_FFFF == 0 && self.scale() <= 28
    }

    #[inline]
    fn decode(b: &[u8; 16]) -> Result<Self> {
        let (flags, rest) = b.split_first_chunk::<4>().ok_or_else(Error::end)?;
        let (hi, lo) = rest.split_first_chunk::<4>().ok_or_else(Error::end)?;
        let lo = lo.first_chunk::<8>().ok_or_else(Error::end)?;
        let value =
            Self { flags: i32::from_le_bytes(*flags), hi: u32::from_le_bytes(*hi), lo: u64::from_le_bytes(*lo) };
        // .NET copies any bits; a scale past 28 or other flag bits make a decimal .NET's arithmetic misreads.
        if !value.is_valid() {
            return Err(Error::new(ErrorKind::InvalidDecimal, value.flags));
        }
        Ok(value)
    }

    #[inline]
    pub(crate) fn encode(&self) -> [u8; 16] {
        let mut out = [0u8; 16];
        let (a, rest) = out.split_at_mut(4);
        let (b, c) = rest.split_at_mut(4);
        a.copy_from_slice(&self.flags.to_le_bytes());
        b.copy_from_slice(&self.hi.to_le_bytes());
        c.copy_from_slice(&self.lo.to_le_bytes());
        out
    }
}

fixed!(Decimal, 16);

impl fmt::Display for Decimal {
    /// The exact decimal text (`-0.010`).
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let digits = self.mantissa().to_string();
        let scale = usize::from(self.scale());
        let sign = if self.is_negative() { "-" } else { "" };
        if scale == 0 {
            return write!(f, "{sign}{digits}");
        }
        let padded = format!("{digits:0>width$}", width = scale.saturating_add(1));
        let (int, frac) = padded.split_at(padded.len().saturating_sub(scale));
        write!(f, "{sign}{int}.{frac}")
    }
}

impl core::str::FromStr for Decimal {
    type Err = Error;

    /// `-12.3456`: an optional sign, digits and an optional fraction (at most 28 digits after the point and a
    /// 96-bit integer); the scale is kept (`"1.50"` has scale 2).
    fn from_str(text: &str) -> Result<Self> {
        let bad = || Error::of(ErrorKind::InvalidText);
        let (negative, digits) = match text.strip_prefix('-') {
            Some(rest) => (true, rest),
            None => (false, text.strip_prefix('+').unwrap_or(text)),
        };
        let (int, frac) = digits.split_once('.').unwrap_or((digits, ""));
        if int.is_empty() && frac.is_empty() {
            return Err(bad());
        }
        let mut mantissa: u128 = 0;
        for c in int.chars().chain(frac.chars()) {
            let d = c.to_digit(10).ok_or_else(bad)?;
            mantissa = mantissa.checked_mul(10).and_then(|m| m.checked_add(u128::from(d))).ok_or_else(bad)?;
        }
        let scale = u8::try_from(frac.len()).map_err(|_| bad())?;
        Decimal::new(mantissa, scale, negative)
    }
}

// ---------------------------------------------------------------------- Guid

/// `System.Guid`, as its 16 wire bytes (`Guid.ToByteArray()`: the first three groups little-endian).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, PartialOrd, Ord)]
pub struct Guid(pub [u8; 16]);

impl Guid {
    #[inline]
    fn bad(_: &[u8; 16]) -> u32 {
        0
    }

    #[inline]
    fn wire(b: &[u8; 16]) -> Self {
        Self(*b)
    }

    const CANONICAL_ALIGN: usize = 4;

    /// The Guid whose text form, read as one big-endian 128-bit number, is `value`
    /// (`0x00112233_4455_6677_8899_aabbccddeeff` is `00112233-4455-6677-8899-aabbccddeeff`).
    pub fn from_u128(value: u128) -> Self {
        let be = value.to_be_bytes();
        let mut b = [0u8; 16];
        for (dst, src) in b.iter_mut().zip([3usize, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15]) {
            *dst = be.get(src).copied().unwrap_or(0);
        }
        Self(b)
    }

    /// The text form as a big-endian 128-bit number (the inverse of [`Guid::from_u128`]).
    pub fn to_u128(&self) -> u128 {
        let mut be = [0u8; 16];
        for (dst, src) in be.iter_mut().zip([3usize, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15]) {
            *dst = self.0.get(src).copied().unwrap_or(0);
        }
        u128::from_be_bytes(be)
    }

    #[inline]
    fn decode(b: &[u8; 16]) -> Result<Self> {
        Ok(Self(*b))
    }

    #[inline]
    fn encode(&self) -> [u8; 16] {
        self.0
    }
}

fixed!(Guid, 16);

impl fmt::Display for Guid {
    /// The usual text form, `00112233-4455-6677-8899-aabbccddeeff`.
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let v = self.to_u128();
        write!(
            f,
            "{:08x}-{:04x}-{:04x}-{:04x}-{:012x}",
            (v >> 96) as u32,
            (v >> 80) as u16,
            (v >> 64) as u16,
            (v >> 48) as u16,
            v & 0xFFFF_FFFF_FFFF
        )
    }
}

impl core::str::FromStr for Guid {
    type Err = Error;

    /// `00112233-4455-6677-8899-aabbccddeeff` (hex digits in either case, the hyphens where they are).
    fn from_str(text: &str) -> Result<Self> {
        let bad = || Error::of(ErrorKind::InvalidText);
        let b = text.as_bytes();
        if b.len() != 36 || [8, 13, 18, 23].iter().any(|&i| b.get(i) != Some(&b'-')) {
            return Err(bad());
        }
        let mut value: u128 = 0;
        for c in text.chars().filter(|&c| c != '-') {
            let d = c.to_digit(16).ok_or_else(bad)?;
            value = (value << 4) | u128::from(d);
        }
        Ok(Guid::from_u128(value))
    }
}

// ---------------------------------------------------------------------- dates and times

mod time;
pub use time::*;

/// `System.Half`, as its 16 bits. Two are equal as .NET's `Half.Equals` has it (so a set or a dictionary rejects the
/// same repeated keys): -0 equals 0, and every NaN equals every other. Compare the bits for an exact match.
#[derive(Debug, Clone, Copy, Default)]
pub struct Half(pub u16);

impl PartialEq for Half {
    #[inline]
    fn eq(&self, other: &Self) -> bool {
        self.key() == other.key()
    }
}

impl Eq for Half {}

impl core::hash::Hash for Half {
    #[inline]
    fn hash<H: core::hash::Hasher>(&self, state: &mut H) {
        self.key().hash(state);
    }
}

impl Half {
    /// The bits, one pattern for both zeros and one for every NaN.
    #[inline]
    fn key(self) -> u16 {
        match self.0 & 0x7FFF {
            0 => 0,
            0x7C01.. => 0x7E00,
            _ => self.0,
        }
    }

    #[inline]
    fn bad(_: &[u8; 2]) -> u32 {
        0
    }

    #[inline]
    fn wire(b: &[u8; 2]) -> Self {
        Self(u16::from_le_bytes(*b))
    }

    const CANONICAL_ALIGN: usize = 2;

    #[inline]
    fn decode(b: &[u8; 2]) -> Result<Self> {
        Ok(Self(u16::from_le_bytes(*b)))
    }

    #[inline]
    fn encode(&self) -> [u8; 2] {
        self.0.to_le_bytes()
    }
}

fixed!(Half, 2);

/// `System.Text.Rune`: a Unicode scalar value (as an `i32`). Values that are not one are rejected.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct Rune(pub char);

impl Default for Rune {
    fn default() -> Self {
        Self('\0')
    }
}

impl Rune {
    #[inline]
    fn bad(b: &[u8; 4]) -> u32 {
        let v = u32::from_le_bytes(*b);
        // A scalar value: below 0x110000 and not a surrogate.
        u32::from(v >= 0x11_0000) | u32::from(v.wrapping_sub(0xD800) < 0x800)
    }

    #[inline]
    fn wire(b: &[u8; 4]) -> Self {
        Self(char::from_u32(u32::from_le_bytes(*b)).unwrap_or_default())
    }

    const CANONICAL_ALIGN: usize = 4;

    #[inline]
    fn decode(b: &[u8; 4]) -> Result<Self> {
        let v = u32::from_le_bytes(*b);
        char::from_u32(v).map(Self).ok_or_else(|| Error::new(ErrorKind::InvalidChar, v as i32))
    }

    #[inline]
    fn encode(&self) -> [u8; 4] {
        u32::from(self.0).to_le_bytes()
    }
}

fixed!(Rune, 4);

// ---------------------------------------------------------------------- variable-size values

/// `System.Version`: major, minor, build and revision; an undefined build or revision is -1. Null is a major of -1
/// (read it as `Option<Version>`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default, PartialOrd, Ord)]
pub struct Version {
    pub major: i32,
    pub minor: i32,
    pub build: i32,
    pub revision: i32,
}

impl NinoRead for Version {
    const MIN_SIZE: usize = 4;

    fn read(r: &mut Reader<'_>) -> Result<Self> {
        Self::read_option(r)?.ok_or_else(Error::null)
    }

    /// As .NET's constructors: a negative major (other than -1) or minor is invalid, and a negative build makes
    /// build and revision undefined (-1), as does a negative revision.
    fn read_option(r: &mut Reader<'_>) -> Result<Option<Self>> {
        let major = r.i32()?;
        if major == -1 {
            return Ok(None);
        }
        let parts = r.array::<12>()?;
        let (minor, rest) = parts.split_first_chunk::<4>().ok_or_else(Error::end)?;
        let (build, revision) = rest.split_first_chunk::<4>().ok_or_else(Error::end)?;
        let revision = revision.first_chunk::<4>().ok_or_else(Error::end)?;
        let (minor, build, revision) =
            (i32::from_le_bytes(*minor), i32::from_le_bytes(*build), i32::from_le_bytes(*revision));
        if major < 0 || minor < 0 {
            return Err(Error::of(ErrorKind::InvalidVersion));
        }
        let (build, revision) = if build < 0 { (-1, -1) } else { (build, revision.max(-1)) };
        Ok(Some(Self { major, minor, build, revision }))
    }
}

impl NinoWrite for Version {
    fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
        w.i32(self.major);
        w.i32(self.minor);
        w.i32(self.build);
        w.i32(self.revision);
        Ok(())
    }

    fn write_option<'a>(value: Option<&'a Self>, w: &mut Writer<'a>) -> Result<()> {
        w.or_null_length(value)
    }
}

/// `System.Numerics.BigInteger`: its two's complement bytes, least significant first, minimal length (as
/// `ToByteArray()`). Zero is `[0]`. Reading rejects a longer form (.NET reads it).
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct BigInteger(Vec<u8>);

impl Default for BigInteger {
    fn default() -> Self {
        Self(vec![0])
    }
}

impl BigInteger {
    /// From two's complement bytes, least significant first (any length; empty is zero).
    pub fn from_signed_bytes_le(bytes: &[u8]) -> Self {
        let negative = bytes.last().is_some_and(|&b| b & 0x80 != 0);
        let fill = if negative { 0xFF } else { 0 };
        let mut len = bytes.len();
        // Drop sign bytes that the next byte's top bit repeats.
        while len > 1 {
            let (Some(&last), Some(&next)) = (bytes.get(len.saturating_sub(1)), bytes.get(len.saturating_sub(2)))
            else {
                break;
            };
            if last != fill || (next & 0x80 != 0) != negative {
                break;
            }
            len = len.saturating_sub(1);
        }
        match bytes.get(..len) {
            Some(b) if !b.is_empty() => Self(b.to_vec()),
            _ => Self(vec![0]),
        }
    }

    /// The minimal two's complement bytes, least significant first.
    pub fn to_signed_bytes_le(&self) -> &[u8] {
        &self.0
    }

    pub fn from_i128(v: i128) -> Self {
        Self::from_signed_bytes_le(&v.to_le_bytes())
    }

    /// The value, when it fits in an `i128`.
    pub fn to_i128(&self) -> Option<i128> {
        if self.0.len() > 16 {
            return None;
        }
        let fill = if self.0.last().is_some_and(|&b| b & 0x80 != 0) { 0xFF } else { 0 };
        let mut b = [fill; 16];
        for (dst, src) in b.iter_mut().zip(&self.0) {
            *dst = *src;
        }
        Some(i128::from_le_bytes(b))
    }
}

impl fmt::Display for BigInteger {
    /// The decimal text (`-129`).
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let negative = self.0.last().is_some_and(|&b| b & 0x80 != 0);
        // The magnitude, least significant byte first.
        let mut mag = self.0.clone();
        if negative {
            let mut carry = true;
            for b in &mut mag {
                let (v, c) = (!*b).overflowing_add(u8::from(carry));
                *b = v;
                carry = c;
            }
        }
        let mut digits = Vec::new();
        while mag.iter().any(|&b| b != 0) {
            let mut rem = 0u32;
            for b in mag.iter_mut().rev() {
                let cur = (rem << 8) | u32::from(*b);
                *b = (cur / 10) as u8;
                rem = cur % 10;
            }
            digits.push(char::from(b'0'.wrapping_add(rem as u8)));
        }
        if digits.is_empty() {
            digits.push('0');
        }
        if negative {
            digits.push('-');
        }
        f.write_str(&digits.iter().rev().collect::<String>())
    }
}

impl core::str::FromStr for BigInteger {
    type Err = Error;

    /// Decimal text with an optional sign.
    fn from_str(text: &str) -> Result<Self> {
        let (negative, digits) = match text.strip_prefix('-') {
            Some(rest) => (true, rest),
            None => (false, text.strip_prefix('+').unwrap_or(text)),
        };
        if digits.is_empty() {
            return Err(Error::of(ErrorKind::InvalidText));
        }
        // The magnitude, least significant byte first: times 10 plus the digit, for each digit.
        let mut mag: Vec<u8> = vec![0];
        for c in digits.chars() {
            let mut carry = c.to_digit(10).ok_or_else(|| Error::of(ErrorKind::InvalidText))?;
            for b in &mut mag {
                let v = u32::from(*b).wrapping_mul(10).wrapping_add(carry); // at most 255 * 10 + 9 + 255
                *b = v as u8;
                carry = v >> 8;
            }
            while carry != 0 {
                mag.push(carry as u8);
                carry >>= 8;
            }
        }
        mag.push(0); // room for the sign bit
        if negative {
            let mut carry = true;
            for b in &mut mag {
                let (v, c) = (!*b).overflowing_add(u8::from(carry));
                *b = v;
                carry = c;
            }
        }
        Ok(Self::from_signed_bytes_le(&mag))
    }
}

impl NinoRead for BigInteger {
    const MIN_SIZE: usize = 4;

    fn read(r: &mut Reader<'_>) -> Result<Self> {
        let count = r.i32()?;
        let n = usize::try_from(count).map_err(|_| Error::length(count))?;
        if n == 0 {
            // .NET reads a count of 0 as zero (the specification, 3.5), though it never writes one.
            return Ok(Self::default());
        }
        if n > r.remaining() {
            return Err(Error::length(count));
        }
        // Only the minimal form, as `ToByteArray()` writes it (.NET reads longer forms too; see the README).
        let value = Self::from_signed_bytes_le(r.take(n)?);
        if value.0.len() != n {
            return Err(Error::length(count));
        }
        Ok(value)
    }
}

impl NinoWrite for BigInteger {
    fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
        w.length(self.0.len())?;
        w.bytes(&self.0);
        Ok(())
    }
}

/// `System.Collections.BitArray`: the bit count, then the bits, eight per byte, least significant bit first.
/// Reading rejects bits set past the count (.NET ignores them; see the README).
#[derive(Debug, Clone, PartialEq, Eq, Hash, Default)]
pub struct BitArray {
    len: usize,
    bytes: Vec<u8>,
}

impl BitArray {
    pub fn from_bools(bits: &[bool]) -> Self {
        let mut bytes = vec![0u8; bits.len().div_ceil(8)];
        for (i, &bit) in bits.iter().enumerate() {
            if let Some(b) = bytes.get_mut(i / 8) {
                *b |= u8::from(bit) << (i % 8);
            }
        }
        Self { len: bits.len(), bytes }
    }

    pub fn len(&self) -> usize {
        self.len
    }

    pub fn is_empty(&self) -> bool {
        self.len == 0
    }

    pub fn get(&self, i: usize) -> Option<bool> {
        if i >= self.len {
            return None;
        }
        self.bytes.get(i / 8).map(|b| b >> (i % 8) & 1 != 0)
    }

    pub fn to_bools(&self) -> Vec<bool> {
        (0..self.len).map(|i| self.get(i).unwrap_or(false)).collect()
    }
}

impl NinoRead for BitArray {
    const MIN_SIZE: usize = 4;

    fn read(r: &mut Reader<'_>) -> Result<Self> {
        Self::read_option(r)?.ok_or_else(Error::null)
    }

    fn read_option(r: &mut Reader<'_>) -> Result<Option<Self>> {
        let count = r.i32()?;
        if count == -1 {
            return Ok(None);
        }
        let len = usize::try_from(count).map_err(|_| Error::length(count))?;
        let size = len.div_ceil(8);
        if size > r.remaining() {
            return Err(Error::length(count));
        }
        let bytes = r.take(size)?.to_vec();
        let used = len % 8;
        if used != 0 && bytes.last().is_some_and(|&b| b >> used != 0) {
            return Err(Error::of(ErrorKind::InvalidBits));
        }
        Ok(Some(Self { len, bytes }))
    }
}

impl NinoWrite for BitArray {
    fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
        w.length(self.len)?;
        w.bytes(&self.bytes);
        Ok(())
    }

    fn write_option<'a>(value: Option<&'a Self>, w: &mut Writer<'a>) -> Result<()> {
        w.or_null_length(value)
    }
}

// ---------------------------------------------------------------------- strings

/// A string in the default encoding kept as its UTF-16 code units, so unpaired surrogates survive a round trip
/// (a `String` reads them as U+FFFD). Null is `Option<WideString>`.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Default, PartialOrd, Ord)]
pub struct WideString(pub Vec<u16>);

impl WideString {
    /// The text, each unpaired surrogate as U+FFFD.
    pub fn to_string_lossy(&self) -> String {
        String::from_utf16_lossy(&self.0)
    }
}

impl From<&str> for WideString {
    fn from(s: &str) -> Self {
        Self(s.encode_utf16().collect())
    }
}

impl NinoRead for WideString {
    const MIN_SIZE: usize = 1;

    fn read(r: &mut Reader<'_>) -> Result<Self> {
        r.utf16()?.map(Self).ok_or_else(Error::null)
    }

    fn read_option(r: &mut Reader<'_>) -> Result<Option<Self>> {
        Ok(r.utf16()?.map(Self))
    }
}

impl NinoWrite for WideString {
    fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
        w.utf16(Some(&self.0))
    }

    fn write_option<'a>(value: Option<&'a Self>, w: &mut Writer<'a>) -> Result<()> {
        w.utf16(value.map(|v| v.0.as_slice()))
    }
}

/// A string written as UTF-8 (a `[NinoUtf8]` member). Null is `Option<Utf8>`.
#[derive(Debug, Clone, PartialEq, Eq, Hash, Default, PartialOrd, Ord)]
pub struct Utf8(pub String);

impl NinoRead for Utf8 {
    const MIN_SIZE: usize = 1;

    fn read(r: &mut Reader<'_>) -> Result<Self> {
        r.utf8()?.map(Self).ok_or_else(Error::null)
    }

    fn read_option(r: &mut Reader<'_>) -> Result<Option<Self>> {
        Ok(r.utf8()?.map(Self))
    }
}

impl NinoWrite for Utf8 {
    fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
        w.utf8(Some(&self.0))
    }

    fn write_option<'a>(value: Option<&'a Self>, w: &mut Writer<'a>) -> Result<()> {
        w.utf8(value.map(|v| v.0.as_str()))
    }
}

/// `Nullable<T>` of a raw `T` in the canonical layout (the specification, 5.2 and 6.2): the presence byte, zeros up to
/// `T`'s alignment, then `T` (zero when absent). What a raw struct holds as a `T?` field and a [`NullableSlot`]
/// is.
impl<T: Raw> Raw for Option<T> {
    const SIZE: usize = T::ALIGN.saturating_add(T::SIZE);
    const ALIGN: usize = T::ALIGN;

    #[inline]
    fn decode_raw(bytes: &[u8]) -> Result<Self> {
        let (flag, value) = bytes.split_at_checked(T::ALIGN).ok_or_else(Error::end)?;
        let value = value.get(..T::SIZE).ok_or_else(Error::end)?;
        if nullable_present(flag, value)? {
            T::decode_raw(value).map(Some)
        } else {
            Ok(None)
        }
    }

    #[inline]
    fn encode_raw(&self, out: &mut [u8]) {
        if let Some(v) = self {
            let (flag, value) = out.split_at_mut(T::ALIGN.min(out.len()));
            if let Some(f) = flag.first_mut() {
                *f = 1;
            }
            v.encode_raw(value);
        }
    }
}

#[inline]
fn nullable_present(presence: &[u8], value: &[u8]) -> Result<bool> {
    let (&flag, padding) = presence.split_first().ok_or_else(Error::end)?;
    if flag > 1 {
        return Err(Error::new(ErrorKind::InvalidPresence, i32::from(flag)));
    }
    // Accumulate without early exits so the compiler can use word or vector loads.
    let set = |bytes: &[u8]| bytes.iter().fold(0, |all, &b| all | b) != 0;
    if set(padding) || (flag == 0 && set(value)) {
        return Err(Error::of(ErrorKind::InvalidBits));
    }
    Ok(flag == 1)
}

/// .NET's `NinoNullable<T>` (`Nino.Core`), a nullable raw `T` that is written as its memory wherever it is (a member,
/// an element of any collection, a field of a raw struct), `2 * size(T)` bytes: the presence, a whole `T` (0 or 1 in
/// its first byte, zeros above), then the value, zeros when absent. A `T?` is not these bytes: alone it is a
/// presence byte and the value only when present (`Option<T>`), and in an array a stride of `T`'s alignment plus
/// its size ([`NullableSlot`]), which is the same only for a `T` as large as its alignment.
///
/// It wraps the `Option<T>` it stands for (`.0`, [`From`] both ways, [`core::ops::Deref`]). Reading rejects a
/// presence other than 0 or 1, a byte set above it and an absent value that is not zeros, as .NET's untrusted mode
/// does.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct NinoNullable<T>(pub Option<T>);

impl<T> Default for NinoNullable<T> {
    fn default() -> Self {
        Self(None)
    }
}

impl<T> From<Option<T>> for NinoNullable<T> {
    fn from(value: Option<T>) -> Self {
        Self(value)
    }
}

impl<T> From<NinoNullable<T>> for Option<T> {
    fn from(value: NinoNullable<T>) -> Self {
        value.0
    }
}

impl<T> core::ops::Deref for NinoNullable<T> {
    type Target = Option<T>;

    fn deref(&self) -> &Option<T> {
        &self.0
    }
}

impl<T> core::ops::DerefMut for NinoNullable<T> {
    fn deref_mut(&mut self) -> &mut Option<T> {
        &mut self.0
    }
}

impl<T: Raw> Raw for NinoNullable<T> {
    const SIZE: usize = T::SIZE.saturating_mul(2);
    const ALIGN: usize = T::ALIGN;

    #[inline]
    fn decode_raw(bytes: &[u8]) -> Result<Self> {
        let (presence, value) = bytes.split_at_checked(T::SIZE).ok_or_else(Error::end)?;
        let value = value.get(..T::SIZE).ok_or_else(Error::end)?;
        if nullable_present(presence, value)? {
            T::decode_raw(value).map(|v| Self(Some(v)))
        } else {
            Ok(Self(None))
        }
    }

    #[inline]
    fn encode_raw(&self, out: &mut [u8]) {
        if let (Some(v), Some((presence, value))) = (&self.0, out.split_at_mut_checked(T::SIZE)) {
            if let Some(flag) = presence.first_mut() {
                *flag = 1;
            }
            v.encode_raw(value);
        }
    }
}

/// `N` values of a raw `T` one after another, without a length (the specification, 5.2): the one field of an
/// `[InlineArray(N)]` struct, and a `fixed T X[N]` buffer. A .NET array is a `Vec<T>`. Reading checks each value as it
/// checks a `T` alone. .NET has no such array of no values, and one here does not build:
///
/// ```compile_fail
/// let none: [i32; 0] = nino::deserialize(&[]).unwrap();
/// ```
impl<T: Raw + Default, const N: usize> Raw for [T; N] {
    const SIZE: usize = {
        assert!(N > 0, "an array of raw values holds at least one");
        T::SIZE.saturating_mul(N)
    };
    const ALIGN: usize = T::ALIGN;

    #[inline]
    fn decode_raw(bytes: &[u8]) -> Result<Self> {
        let bytes = bytes.get(..<Self as Raw>::SIZE).ok_or_else(Error::end)?;
        let mut values = core::array::from_fn(|_| T::default());
        for (value, b) in values.iter_mut().zip(bytes.chunks_exact(T::SIZE.max(1))) {
            *value = T::decode_raw(b)?;
        }
        Ok(values)
    }

    #[inline]
    fn encode_raw(&self, out: &mut [u8]) {
        for (value, b) in self.iter().zip(out.chunks_exact_mut(T::SIZE.max(1))) {
            value.encode_raw(b);
        }
    }
}

/// [`NinoRead`] and [`NinoWrite`] of a generic [`Raw`] type: `raw_read!` and `raw_write!` take a block of a constant
/// size, which a generic `T` cannot give on stable Rust.
macro_rules! generic_raw {
    ([$($params:tt)*] $t:ty) => {
        impl<$($params)*> NinoRead for $t {
            const MIN_SIZE: usize = <Self as Raw>::SIZE;
            const FIXED_SIZE: usize = <Self as Raw>::SIZE;

            #[inline]
            fn decode_fixed(b: &[u8]) -> Result<Self> {
                Self::decode_raw(b)
            }

            #[inline]
            fn read(r: &mut Reader<'_>) -> Result<Self> {
                Self::decode_raw(r.take(<Self as Raw>::SIZE)?)
            }
        }

        impl<$($params)*> NinoWrite for $t {
            const FIXED_SIZE: usize = <Self as Raw>::SIZE;

            #[inline]
            fn encode_fixed(&self, out: &mut [u8]) {
                self.encode_raw(out);
            }

            #[inline]
            fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
                self.encode_raw(w.reserve(<Self as Raw>::SIZE));
                Ok(())
            }
        }
    };
}

generic_raw!([T: Raw] NinoNullable<T>);
generic_raw!([T: Raw + Default, const N: usize] [T; N]);

// ---------------------------------------------------------------------- arrays

/// A `T?` of a raw `T` as the element of a sequence (the specification, 6.2): a slot of `align(T) + size(T)` bytes
/// in every sequence, the presence byte first and the value at offset `align(T)`, zeroed when absent. The element
/// type of every collection of them: `Vec<NullableSlot<i32>>` is an `int?[]` or a `List<int?>`,
/// `HashSet<NullableSlot<i32>>` a `HashSet<int?>`, `Grid<NullableSlot<i32>, 2>` an `int?[,]`. A single `T?` (a
/// member, a map's key or value, a tuple's item) is not these bytes: it is an `Option<T>`, a presence byte and the
/// value only when present.
///
/// It wraps the `Option<T>` it stands for (`.0`, [`From`] both ways, [`core::ops::Deref`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct NullableSlot<T>(pub Option<T>);

impl<T> Default for NullableSlot<T> {
    fn default() -> Self {
        Self(None)
    }
}

impl<T> From<Option<T>> for NullableSlot<T> {
    fn from(value: Option<T>) -> Self {
        Self(value)
    }
}

impl<T> From<NullableSlot<T>> for Option<T> {
    fn from(value: NullableSlot<T>) -> Self {
        value.0
    }
}

impl<T> core::ops::Deref for NullableSlot<T> {
    type Target = Option<T>;

    fn deref(&self) -> &Option<T> {
        &self.0
    }
}

impl<T> core::ops::DerefMut for NullableSlot<T> {
    fn deref_mut(&mut self) -> &mut Option<T> {
        &mut self.0
    }
}

// The slot is `Raw for Option<T>`; a collection reads and writes a run of them as one block (`FIXED_SIZE`).
impl<T: Raw> NinoRead for NullableSlot<T> {
    const MIN_SIZE: usize = <Option<T> as Raw>::SIZE;
    const FIXED_SIZE: usize = <Option<T> as Raw>::SIZE;

    #[inline]
    fn decode_fixed(b: &[u8]) -> Result<Self> {
        Option::<T>::decode_raw(b).map(Self)
    }

    #[inline]
    fn read(r: &mut Reader<'_>) -> Result<Self> {
        Self::decode_fixed(r.take(<Option<T> as Raw>::SIZE)?)
    }
}

impl<T: Raw> NinoWrite for NullableSlot<T> {
    const FIXED_SIZE: usize = <Option<T> as Raw>::SIZE;

    #[inline]
    fn encode_fixed(&self, out: &mut [u8]) {
        self.0.encode_raw(out);
    }

    #[inline]
    fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
        self.0.encode_raw(w.reserve(<Option<T> as Raw>::SIZE));
        Ok(())
    }
}

/// A multi-dimensional array `T[,]` of rank `R`: its lengths, then the elements in row-major order (the
/// last index varies fastest). Null is a first length of -1 (read it as `Option<Grid<T, R>>`).
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct Grid<T, const R: usize> {
    dims: [usize; R],
    data: Vec<T>,
}

impl<T, const R: usize> Grid<T, R> {
    /// A grid of `dims` holding `data` (row-major); `None` when the lengths do not multiply to `data.len()`.
    pub fn new(dims: [usize; R], data: Vec<T>) -> Option<Self> {
        let count = dims.iter().try_fold(1usize, |n, &d| n.checked_mul(d))?;
        (count == data.len()).then_some(Self { dims, data })
    }

    pub fn dims(&self) -> [usize; R] {
        self.dims
    }

    pub fn data(&self) -> &[T] {
        &self.data
    }

    pub fn into_data(self) -> Vec<T> {
        self.data
    }
}

/// .NET's `Array.MaxLength`: the longest dimension of a multi-dimensional array it reads.
const MAX_ARRAY_LENGTH: i32 = 0x7FFF_FFC7;

impl<T: NinoRead, const R: usize> NinoRead for Grid<T, R> {
    const MAY_DEFER: bool = T::MAY_DEFER;
    const MIN_SIZE: usize = 4;

    fn read(r: &mut Reader<'_>) -> Result<Self> {
        Self::read_option(r)?.ok_or_else(Error::null)
    }

    fn read_option(r: &mut Reader<'_>) -> Result<Option<Self>> {
        let mut dims = [0usize; R];
        let mut count = 1u64;
        for (i, dim) in dims.iter_mut().enumerate() {
            let length = r.i32()?;
            if i == 0 && length == -1 {
                return Ok(None);
            }
            // As .NET's `MultiDim.TryReadShape`: no length below 0 or above `Array.MaxLength`, and each product of
            // the lengths so far within a `u32`.
            if !(0..=MAX_ARRAY_LENGTH).contains(&length) {
                return Err(Error::length(length));
            }
            count = count.saturating_mul(length as u64);
            if count > u64::from(u32::MAX) {
                return Err(Error::length(i32::MAX));
            }
            *dim = length as usize;
        }
        // Only then against the bytes left: a later length of 0 makes any earlier one valid (.NET writes
        // `new int[1000, 0]` as its 8 bytes of lengths).
        if count.saturating_mul(T::MIN_SIZE.max(1) as u64) > r.remaining() as u64 {
            return Err(Error::length(i32::try_from(count).unwrap_or(i32::MAX)));
        }
        let count = usize::try_from(count).map_err(|_| Error::too_large())?;
        let mark = r.defer_mark();
        let data = T::read_many(r, count)?;
        if T::MAY_DEFER {
            r.defer_trail(mark, Step::Field(crate::field!(Self, data)));
        }
        Ok(Some(Self { dims, data }))
    }
}

impl<T: NinoWrite, const R: usize> NinoWrite for Grid<T, R> {
    fn write<'a>(&'a self, w: &mut Writer<'a>) -> Result<()> {
        for &d in &self.dims {
            w.length(d)?;
        }
        T::write_many(&self.data, w)
    }

    fn write_option<'a>(value: Option<&'a Self>, w: &mut Writer<'a>) -> Result<()> {
        w.or_null_length(value)
    }
}
