package nino

import (
	"bytes"
	"errors"
	"math"
	"math/rand"
	"slices"
	"testing"
	"unsafe"
)

type uniqueKind int16

// checkUnique reads keys as a set and as a dictionary and checks the result against a map: the same values when
// every key differs, CodeDuplicateKey otherwise.
func checkUnique[K comparable](t *testing.T, keys []K, writeKey func(*Writer, K), readKey func(*Reader) K, size int) {
	t.Helper()
	distinct := map[K]struct{}{}
	for _, k := range keys {
		distinct[k] = struct{}{}
	}
	repeated := len(distinct) != len(keys)
	duplicate := func(err error) bool {
		var e *Error
		return errors.As(err, &e) && e.Code == CodeDuplicateKey
	}

	w := NewWriter(0)
	writeSlice(w, keys, writeKey)
	r := NewReader(w.Bytes())
	got := readUnique(r, size, readKey)
	if repeated != duplicate(r.Err()) || repeated != (got == nil) || !repeated && (r.Err() != nil || !slices.Equal(got, keys)) {
		t.Fatalf("set of %d keys (repeated %v): got %v, %v", len(keys), repeated, got, r.Err())
	}
	// CheckUniqueValues alone, as generated code calls it after reading the elements itself.
	r = NewReader(nil)
	values := CheckUniqueValues(r, slices.Clone(keys))
	if repeated != duplicate(r.Err()) || repeated != (values == nil) || !repeated && !slices.Equal(values, keys) {
		t.Fatalf("CheckUniqueValues of %d keys (repeated %v): got %v, %v", len(keys), repeated, values, r.Err())
	}

	entries := make([]Entry[K, int32], len(keys))
	for i, k := range keys {
		entries[i] = Entry[K, int32]{k, int32(i)}
	}
	w = NewWriter(0)
	writeEntries(w, entries, writeKey, (*Writer).I32)
	r = NewReader(w.Bytes())
	gotEntries := readUniqueEntries(r, size+4, readKey, (*Reader).I32)
	if repeated != duplicate(r.Err()) || repeated != (gotEntries == nil) || !repeated && (r.Err() != nil || !slices.Equal(gotEntries, entries)) {
		t.Fatalf("dictionary of %d keys (repeated %v): got %v, %v", len(keys), repeated, gotEntries, r.Err())
	}

	// CheckUniqueKeys alone, as generated code calls it after reading the pairs itself.
	r = NewReader(nil)
	checked := CheckUniqueKeys(r, slices.Clone(entries))
	if repeated != duplicate(r.Err()) || repeated != (checked == nil) || !repeated && !slices.Equal(checked, entries) {
		t.Fatalf("CheckUniqueKeys of %d keys (repeated %v): got %v, %v", len(keys), repeated, checked, r.Err())
	}
}

// TestUniqueNilAndFailed: nil stays nil without failing, and a reader that already failed gets nil and keeps
// its first error.
func TestUniqueNilAndFailed(t *testing.T) {
	r := NewReader(nil)
	if CheckUniqueValues[int32](r, nil) != nil || r.Err() != nil {
		t.Fatalf("nil set: %v", r.Err())
	}
	if CheckUniqueKeys[int32, int32](r, nil) != nil || r.Err() != nil {
		t.Fatalf("nil: %v", r.Err())
	}
	r.Fail(CodeEndOfData, "")
	if CheckUniqueKeys(r, []Entry[string, int32]{{"a", 1}}) != nil {
		t.Fatal("a failed reader returned the pairs")
	}
	if CheckUniqueValues(r, []string{"a"}) != nil || CheckUniqueValues(r, []int64{1}) != nil {
		t.Fatal("a failed reader returned the elements")
	}
	var e *Error
	if !errors.As(r.Err(), &e) || e.Code != CodeEndOfData {
		t.Fatalf("first error replaced: %v", r.Err())
	}
}

// uniqueKeys checks every length up to 100 (pairs up to 16 keys, then a table on the stack) with distinct keys, then
// with each pair of positions holding the same key, and random keys from a small range.
func uniqueKeys[K comparable](t *testing.T, key func(int) K, writeKey func(*Writer, K), readKey func(*Reader) K, size int) {
	t.Helper()
	rng := rand.New(rand.NewSource(1))
	for n := 0; n <= 100; n++ {
		keys := make([]K, n)
		for i := range keys {
			keys[i] = key(i*37 - 1000)
		}
		checkUnique(t, keys, writeKey, readKey, size)
		step := 1
		if n > 20 {
			step = 7
		}
		for i := 0; i < n; i += step {
			for j := i + 1; j < n; j += step {
				dup := slices.Clone(keys)
				dup[j] = dup[i]
				checkUnique(t, dup, writeKey, readKey, size)
			}
		}
		for i := range keys {
			keys[i] = key(rng.Intn(2*n + 1))
		}
		checkUnique(t, keys, writeKey, readKey, size)
	}
}

func TestUniqueIntegerKeys(t *testing.T) {
	uniqueKeys(t, func(i int) int8 { return int8(i % 120) }, (*Writer).I8, (*Reader).I8, 1)
	uniqueKeys(t, func(i int) uint8 { return uint8(i) }, (*Writer).U8, (*Reader).U8, 1)
	uniqueKeys(t, func(i int) uniqueKind { return uniqueKind(i) },
		func(w *Writer, k uniqueKind) { w.I16(int16(k)) }, func(r *Reader) uniqueKind { return uniqueKind(r.I16()) }, 2)
	uniqueKeys(t, func(i int) int32 { return int32(i) << 20 }, (*Writer).I32, (*Reader).I32, 4)
	uniqueKeys(t, func(i int) uint32 { return uint32(i) * 0x01000193 }, (*Writer).U32, (*Reader).U32, 4)
	uniqueKeys(t, func(i int) int64 { return int64(i) << 40 }, (*Writer).I64, (*Reader).I64, 8)
	uniqueKeys(t, func(i int) uint64 { return uint64(i) * 0x9E3779B97F4A7C15 }, (*Writer).U64, (*Reader).U64, 8)
	// Floats (by their bits, NaN and -0 in TestUniqueFloatsAsDotNet) and strings (their own table).
	uniqueKeys(t, func(i int) float64 { return float64(i) / 4 }, (*Writer).F64, (*Reader).F64, 8)
	uniqueKeys(t, func(i int) string { return string(rune('a'+i%26)) + string(rune('a'+i/26%26)) },
		(*Writer).String, (*Reader).String, 1)
}

func TestUniqueBytewiseKeys(t *testing.T) {
	type padded struct {
		A byte
		B uint64
	}
	type nested struct {
		Id Guid
		Hi [2]uint64
	}
	if bytewiseKeySize[Guid]() != 16 || bytewiseKeySize[Int128]() != 16 || bytewiseKeySize[nested]() != 32 {
		t.Fatal("packed pointer-free keys did not use the bytewise check")
	}
	if bytewiseKeySize[padded]() != 0 || bytewiseKeySize[Decimal]() != 0 ||
		bytewiseKeySize[struct{ F float64 }]() != 0 || bytewiseKeySize[struct{ P *int }]() != 0 ||
		bytewiseKeySize[DateTimeOffset]() != 0 {
		t.Fatal("noncanonical or pointer-bearing key used the bytewise check")
	}
	for _, n := range []int{2, 16, 17, 1024} {
		keys := make([]Guid, n)
		for i := range keys {
			keys[i][0], keys[i][15] = byte(i), byte(i>>8)
		}
		checkUnique(t, keys, (*Writer).Guid, (*Reader).Guid, 16)
		keys[n-1] = keys[0]
		checkUnique(t, keys, (*Writer).Guid, (*Reader).Guid, 16)
	}
}

func TestPreparedKeyCheck(t *testing.T) {
	check := PrepareKeyCheck[Guid]()
	keys := make([]Guid, 32)
	entries := make([]Entry[Guid, uint64], len(keys))
	for i := range keys {
		keys[i][0] = byte(i)
		entries[i] = Entry[Guid, uint64]{keys[i], uint64(i)}
	}
	r := NewReader(nil)
	if !slices.Equal(check.Values(r, keys), keys) || !slices.Equal(CheckUniqueKeysWith(r, entries, &check), entries) || r.Failed() {
		t.Fatalf("distinct prepared keys: %v", r.Err())
	}
	keys[len(keys)-1] = keys[0]
	entries[len(entries)-1].Key = keys[0]
	r = NewReader(nil)
	if v := check.Values(r, keys); v != nil || !r.Failed() {
		t.Fatal("prepared set accepted a duplicate")
	}
	r = NewReader(nil)
	if v := CheckUniqueKeysWith(r, entries, &check); v != nil || !r.Failed() {
		t.Fatal("prepared dictionary accepted a duplicate")
	}

	type namedFloat float64
	values := []namedFloat{namedFloat(math.NaN()), namedFloat(math.Float64frombits(0x7ff8000000000002))}
	for _, check := range []KeyCheck[namedFloat]{PrepareKeyCheck[namedFloat](), {}} {
		r = NewReader(nil)
		if v := check.Values(r, values); v != nil || !r.Failed() {
			t.Fatal("float NaN payloads must compare equal")
		}
	}
}

// TestUniqueLargeSets covers larger sets: distinct keys, one repeated pair at both ends and in
// the middle, keys that differ only in their highest byte, and random keys.
func TestUniqueLargeSets(t *testing.T) {
	rng := rand.New(rand.NewSource(2))
	for _, n := range []int{255, 256, 257, 1000, 4099} {
		perm := rng.Perm(n)
		large := func(shift uint) []int64 {
			keys := make([]int64, n)
			for i, p := range perm {
				keys[i] = int64(p) << shift
			}
			return keys
		}
		for _, shift := range []uint{0, 20, 51} {
			keys := large(shift)
			checkUnique(t, keys, (*Writer).I64, (*Reader).I64, 8)
			for _, at := range [][2]int{{0, 1}, {0, n - 1}, {n / 2, n/2 + 1}, {n - 2, n - 1}} {
				dup := slices.Clone(keys)
				dup[at[1]] = dup[at[0]]
				checkUnique(t, dup, (*Writer).I64, (*Reader).I64, 8)
			}
		}
		u16 := make([]uint16, n)
		for i := range u16 {
			u16[i] = uint16(perm[i] * 13)
		}
		checkUnique(t, u16, (*Writer).U16, (*Reader).U16, 2)
		r32 := make([]int32, n)
		for i := range r32 {
			r32[i] = rng.Int31() - 1<<30
		}
		checkUnique(t, r32, (*Writer).I32, (*Reader).I32, 4)
		r32[n-1] = r32[3]
		checkUnique(t, r32, (*Writer).I32, (*Reader).I32, 4)
	}
}

// checkPrimitiveEntries writes e with WritePrimitiveEntries (one block where Entry[K, V] has no padding on a
// little-endian host, else a pair at a time) and checks the bytes are those of writeEntries, then reads them back
// with ReadPrimitiveEntries and checks the pairs and error against readUniqueEntries' (CodeDuplicateKey for a
// repeated key), and that every truncation fails.
func checkPrimitiveEntries[K, V Primitive](t *testing.T, e []Entry[K, V]) {
	t.Helper()
	w := NewWriter(0)
	WritePrimitiveEntries(w, e)
	b := w.Bytes()
	ref := NewWriter(0)
	writeEntries(ref, e, writePrimitive[K], writePrimitive[V])
	if !bytes.Equal(b, ref.Bytes()) {
		t.Fatalf("%T: %d pairs: bytes %x, want %x", e, len(e), b, ref.Bytes())
	}
	code := func(err error) Code {
		var x *Error
		if errors.As(err, &x) {
			return x.Code
		}
		if err != nil {
			return 255
		}
		return 0
	}
	r := NewReader(b)
	got := ReadPrimitiveEntries[K, V](r)
	var p Entry[K, V]
	rr := NewReader(b)
	want := readUniqueEntries(rr, int(unsafe.Sizeof(p.Key)+unsafe.Sizeof(p.Value)), readPrimitive[K], readPrimitive[V])
	if code(r.Err()) != code(rr.Err()) || (got == nil) != (want == nil) || len(got) != len(want) {
		t.Fatalf("%T: %d pairs: got %d, %v; want %d, %v", e, len(e), len(got), r.Err(), len(want), rr.Err())
	}
	if got != nil {
		back := NewWriter(0)
		WritePrimitiveEntries(back, got)
		if !bytes.Equal(back.Bytes(), b) || r.Remaining() != 0 {
			t.Fatalf("%T: %d pairs read back as %x", e, len(e), back.Bytes())
		}
	}
	for cut := range len(b) {
		r := NewReader(b[:cut])
		if v := ReadPrimitiveEntries[K, V](r); v != nil || r.Err() == nil {
			t.Fatalf("%T: %d pairs cut at %d: got %d pairs, %v", e, len(e), cut, len(v), r.Err())
		}
		r = NewReader(b[:cut])
		if m := ReadPrimitiveMap[K, V](r); m != nil || r.Err() == nil {
			t.Fatalf("map[%T]%T: %d pairs cut at %d: got %d pairs, %v", p.Key, p.Value, len(e), cut, len(m), r.Err())
		}
	}
	checkPrimitiveMap[K, V](t, b, code)
}

// checkPrimitiveMap reads b (a dictionary's bytes) with ReadPrimitiveMap and checks the map and error against
// readMap's, then writes the map with WritePrimitiveMap and checks those bytes read back as the same map with
// readMap.
func checkPrimitiveMap[K, V Primitive](t *testing.T, b []byte, code func(error) Code) {
	t.Helper()
	var p Entry[K, V]
	wire := int(unsafe.Sizeof(p.Key) + unsafe.Sizeof(p.Value))
	r, rr := NewReader(b), NewReader(b)
	got := ReadPrimitiveMap[K, V](r)
	want := readMap(rr, wire, readPrimitive[K], readPrimitive[V])
	if code(r.Err()) != code(rr.Err()) || (got == nil) != (want == nil) || !sameMap(got, want) ||
		r.Remaining() != rr.Remaining() {
		t.Fatalf("map[%T]%T: got %d, %v; want %d, %v", p.Key, p.Value, len(got), r.Err(), len(want), rr.Err())
	}
	if got == nil {
		return
	}
	w := NewWriter(0)
	WritePrimitiveMap(w, got)
	back := NewReader(w.Bytes())
	if m := readMap(back, wire, readPrimitive[K], readPrimitive[V]); back.Err() != nil || back.Remaining() != 0 ||
		!sameMap(m, got) || len(w.Bytes()) != 4+len(got)*wire {
		t.Fatalf("map[%T]%T: %d pairs written as %x", p.Key, p.Value, len(got), w.Bytes())
	}
}

// sameMap reports whether a and b hold the same pairs, values compared bit for bit (a NaN equals itself).
func sameMap[K comparable, V any](a, b map[K]V) bool {
	if len(a) != len(b) {
		return false
	}
	for k, x := range a {
		y, ok := b[k]
		if !ok || !equalSlices([]V{x}, []V{y}) {
			return false
		}
	}
	return true
}

// primitiveEntries checks n pairs for each n up to 40 and 1000: distinct keys, then keys from a small range (most
// with a repeated key).
func primitiveEntries[K, V Primitive](t *testing.T, key func(int) K, value func(int) V) {
	t.Helper()
	rng := rand.New(rand.NewSource(3))
	checkPrimitiveEntries[K, V](t, nil)
	for n := 0; n <= 1000; n++ {
		if n > 40 {
			n = 1000
		}
		e := make([]Entry[K, V], n)
		for i := range e {
			e[i] = Entry[K, V]{key(i), value(rng.Int())}
		}
		checkPrimitiveEntries(t, e)
		for i := range e {
			e[i].Key = key(rng.Intn(2*n + 1))
		}
		checkPrimitiveEntries(t, e)
	}
}

func TestPrimitiveEntries(t *testing.T) {
	// No padding: one block on little-endian hosts.
	primitiveEntries(t, func(i int) int32 { return int32(i) << 12 }, func(i int) int32 { return int32(i) })
	primitiveEntries(t, func(i int) uint8 { return uint8(i) }, func(i int) int8 { return int8(i) })
	primitiveEntries(t, func(i int) uint16 { return uint16(i * 7) }, func(i int) uint16 { return uint16(i) })
	primitiveEntries(t, func(i int) int64 { return int64(i) << 40 }, func(i int) float64 { return float64(i) / 3 })
	// Float keys compare as .NET does: -0 and +0 are one key.
	primitiveEntries(t, func(i int) float32 {
		if i == 0 {
			return float32(math.Copysign(0, -1))
		}
		return float32(i) / 2
	}, func(i int) int32 { return int32(i) })
	primitiveEntries(t, func(i int) float64 { return float64(i - 1) }, func(i int) uint64 { return uint64(i) })
	// Padded in memory: a pair at a time everywhere.
	primitiveEntries(t, func(i int) uint8 { return uint8(i) }, func(i int) int64 { return int64(i) << 33 })
	primitiveEntries(t, func(i int) uniqueKind { return uniqueKind(i) }, func(i int) int8 { return int8(i) })
	primitiveEntries(t, func(i int) int64 { return int64(i) }, func(i int) float32 { return float32(i) })
}

// TestUniqueFloatsAsDotNet: floating-point elements and keys are equal as .NET's double.Equals has it: any two NaNs
// (whatever their payload), and -0 with 0, where Go's == and maps keep NaNs apart.
func TestUniqueFloatsAsDotNet(t *testing.T) {
	type namedFloat float64
	quiet, payload := math.NaN(), math.Float64frombits(0x7FF0000000000001)
	for _, n := range []int{2, 16, 17, 300} {
		base := make([]float64, n)
		for i := range base {
			base[i] = float64(i) + 0.5
		}
		for _, pair := range [][2]float64{{quiet, payload}, {quiet, quiet}, {0, math.Copysign(0, -1)}} {
			v := slices.Clone(base)
			v[0], v[n-1] = pair[0], pair[1]
			r := NewReader(nil)
			if CheckUniqueValues(r, v) != nil || r.Err() == nil {
				t.Fatalf("%d float64s with %v and %v: accepted", n, pair[0], pair[1])
			}
			e := []Entry[float64, int32]{{pair[0], 1}, {pair[1], 2}}
			if r = NewReader(nil); CheckUniqueKeys(r, e) != nil || r.Err() == nil {
				t.Fatalf("keys %v and %v: accepted", pair[0], pair[1])
			}
			w := NewWriter(0)
			WritePrimitiveEntries(w, []Entry[namedFloat, int32]{{namedFloat(pair[0]), 1}, {namedFloat(pair[1]), 2}})
			if r = NewReader(w.Bytes()); ReadPrimitiveEntries[namedFloat, int32](r) != nil || r.Err() == nil {
				t.Fatalf("primitive keys %v and %v: accepted", pair[0], pair[1])
			}
			f := make([]float32, n)
			for i := range f {
				f[i] = float32(v[i])
			}
			if r = NewReader(nil); CheckUniqueValues(r, f) != nil || r.Err() == nil {
				t.Fatalf("%d float32s with %v and %v: accepted", n, pair[0], pair[1])
			}
		}
		v := slices.Clone(base)
		v[0] = quiet
		if r := NewReader(nil); CheckUniqueValues(r, v) == nil || r.Err() != nil {
			t.Fatalf("%d float64s with one NaN: %v", n, r.Err())
		}
	}
}

// TestUniqueHalfAndDateTimeAsDotNet: Half.Equals has every NaN equal and -0 equal to 0, DateTime.Equals compares the
// ticks without the kind, where Go's == compares the bits of both.
func TestUniqueHalfAndDateTimeAsDotNet(t *testing.T) {
	const tick, utc, local = DateTime(1), DateTime(1 << 62), DateTime(1 << 63)
	half := func(i int) Half { return Half(i + 1) } // from the smallest subnormal number: no zero
	dateTime := func(i int) DateTime { return DateTime(i+2) | DateTime(i%4)<<62 }
	// 0x7C01 and 0xFE02 are NaNs (signalling, and negative and quiet), 0x7C00 and 0xFC00 the infinities.
	equalAsDotNet(t, half, [][2]Half{{0, 0x8000}, {0x7E01, 0x7E02}, {0x7C01, 0xFE02}, {0x7C01, 0x7C01}, {5000, 5000}}, true)
	equalAsDotNet(t, half, [][2]Half{{0x7C00, 0xFC00}, {0x7C00, 0x7C01}, {0, 0x8001}, {0x8000, 0x7E00}}, false)
	equalAsDotNet(t, dateTime, [][2]DateTime{{tick, tick | utc}, {tick | local, tick | utc}, {0, local}, {0, utc | local}, {tick, tick}}, true)
	equalAsDotNet(t, dateTime, [][2]DateTime{{0, tick}, {utc, tick}, {0, 1 << 61}}, false)
	// The integers of the same sizes keep every bit.
	equalAsDotNet(t, func(i int) uint16 { return uint16(i + 1) }, [][2]uint16{{0, 0x8000}, {0x7E01, 0x7E02}}, false)
	equalAsDotNet(t, func(i int) uint64 { return uint64(i + 2) }, [][2]uint64{{1, 1 | 1<<62}, {0, 1 << 63}}, false)
}

// equalAsDotNet reads n keys, the first and last those of a pair and the others key(i), as every set and dictionary
// of the runtime: two equal keys fail, and keys that differ are read.
func equalAsDotNet[K Primitive](t *testing.T, key func(int) K, pairs [][2]K, equal bool) {
	t.Helper()
	for _, n := range []int{2, 16, 17, 300} {
		for _, pair := range pairs {
			keys := make([]K, n)
			slots := make([]NullableSlot[K], n+1)
			entries := make([]Entry[K, int32], n)
			slotEntries := make([]Entry[NullableSlot[K], int32], n)
			for i := range keys {
				keys[i] = key(i)
				if i == 0 {
					keys[i] = pair[0]
				} else if i == n-1 {
					keys[i] = pair[1]
				}
				slots[i] = NullableSlot[K]{HasValue: true, Value: keys[i]} // and a null last
				entries[i], slotEntries[i] = Entry[K, int32]{keys[i], int32(i)}, Entry[NullableSlot[K], int32]{slots[i], int32(i)}
			}
			check := func(what string, err error, read int) {
				t.Helper()
				var e *Error
				if equal && (!errors.As(err, &e) || e.Code != CodeDuplicateKey) || !equal && (err != nil || read < n) {
					t.Errorf("%s of %d %T with %#x and %#x: %d read, %v", what, n, pair[0], pair[0], pair[1], read, err)
				}
			}
			r := NewReader(nil)
			read := len(CheckUniqueValues(r, keys))
			check("CheckUniqueValues", r.Err(), read)
			r = NewReader(nil)
			read = len(CheckUniqueValues(r, slots))
			check("CheckUniqueValues of slots", r.Err(), read)
			r, prepared := NewReader(nil), PrepareKeyCheck[NullableSlot[K]]()
			read = len(CheckUniqueKeysWith(r, slotEntries, &prepared))
			check("CheckUniqueKeysWith of slots", r.Err(), read)
			kind := kindOf[K]()
			if got := repeatedSorted(unsafe.Pointer(unsafe.SliceData(keys)), n, kind.size, kind.size, kind.form); got != equal {
				t.Errorf("repeatedSorted of %d %T with %#x and %#x: %v", n, pair[0], pair[0], pair[1], got)
			}

			w := NewWriter(0)
			WritePrimitiveEntries(w, entries)
			data := w.Bytes()
			r = NewReader(data)
			read = len(ReadPrimitiveEntries[K, int32](r))
			check("ReadPrimitiveEntries", r.Err(), read)
			r = NewReader(data)
			read = len(ReadPrimitiveMap[K, int32](r))
			check("ReadPrimitiveMap", r.Err(), read)
			r = NewReader(data)
			read = len(readMap(r, kind.size+4, readPrimitive[K], (*Reader).I32))
			check("readMap", r.Err(), read)
			var m map[K]int32
			err := Unmarshal(data, &m)
			check("struct tags", err, len(m))

			w = NewWriter(0)
			WriteNullableSlots(w, slots)
			var set map[NullableSlot[K]]struct{}
			err = Unmarshal(w.Bytes(), &set)
			check("struct tags, a set of slots", err, len(set))
		}
	}
}

// TestUniqueStrings: sets of nullable strings (CheckUniqueStrings) and of strings, small and large, distinct, with a
// repeated string or null at both ends and in the middle, and the fallbacks (a sort, a map) against the tables.
func TestUniqueStrings(t *testing.T) {
	for _, n := range []int{0, 1, 2, 16, 17, 255, 256, 257, 1000} {
		texts := make([]string, n)
		ptrs := make([]*string, n)
		for i := range texts {
			texts[i] = "member " + string(rune('a'+i%26)) + string(rune('0'+i/26%10)) + string(rune('0'+i/260))
			ptrs[i] = &texts[i]
		}
		check := func(v []*string, want bool) {
			t.Helper()
			r := NewReader(nil)
			got := CheckUniqueStrings(r, v)
			if want != (r.Err() != nil) || want != (got == nil) {
				t.Fatalf("%d strings (repeated %v): %v", len(v), want, r.Err())
			}
			p := unsafe.Pointer(unsafe.SliceData(v))
			if repeatedStringsMap(p, len(v), int(unsafe.Sizeof(v[0])), true) != want {
				t.Fatalf("%d strings through the map: want %v", len(v), want)
			}
		}
		check(ptrs, false)
		if r := NewReader(nil); CheckUniqueValues(r, texts) == nil && n > 0 || r.Err() != nil {
			t.Fatalf("%d strings: %v", n, r.Err())
		}
		if n < 2 {
			continue
		}
		for _, at := range [][2]int{{0, 1}, {0, n - 1}, {n/2 - 1, n / 2}} {
			dup := slices.Clone(ptrs)
			copyText := *dup[at[0]]
			dup[at[1]] = &copyText // equal text, another pointer
			check(dup, true)
			dup[at[0]], dup[at[1]] = nil, nil
			check(dup, true)
			dup[at[1]] = ptrs[at[1]]
			check(dup, false)
			plain := slices.Clone(texts)
			plain[at[1]] = plain[at[0]]
			if r := NewReader(nil); CheckUniqueValues(r, plain) != nil || r.Err() == nil {
				t.Fatalf("%d strings with a repeat: accepted", n)
			}
		}
	}
}

// TestUniqueFallbacks: the sort that takes over from the integer table when a key probes too far finds the same
// repeats.
func TestUniqueFallbacks(t *testing.T) {
	rng := rand.New(rand.NewSource(3))
	for _, n := range []int{17, 100, 1000} {
		v := make([]int64, n)
		for i := range v {
			v[i] = rng.Int63()
		}
		p := unsafe.Pointer(unsafe.SliceData(v))
		if repeatedSorted(p, n, 8, 8, formBits) || repeatedBits(p, n, 8, 8, formBits, new([]uint64)) {
			t.Fatalf("%d distinct keys found repeated", n)
		}
		v[n-1] = v[n/3]
		if !repeatedSorted(p, n, 8, 8, formBits) || !repeatedBits(p, n, 8, 8, formBits, new([]uint64)) {
			t.Fatalf("%d keys with a repeat not found", n)
		}
	}
}

// TestMapNaNKeys: Go maps read from the data (readMap, readSet, ReadPrimitiveMap, struct tags) reject a second NaN
// key, which .NET's comparers find equal to the first.
func TestMapNaNKeys(t *testing.T) {
	keys := []float64{1, math.NaN(), 2, math.Float64frombits(0x7FF0000000000001)}
	w := NewWriter(0)
	writeEntries(w, []Entry[float64, int32]{{keys[0], 0}, {keys[1], 1}, {keys[2], 2}, {keys[3], 3}}, (*Writer).F64, (*Writer).I32)
	data := w.Bytes()
	failed := func(r *Reader) bool {
		var e *Error
		return errors.As(r.Err(), &e) && e.Code == CodeDuplicateKey
	}
	if r := NewReader(data); readMap(r, 12, (*Reader).F64, (*Reader).I32) != nil || !failed(r) {
		t.Fatalf("readMap: %v", r.Err())
	}
	if r := NewReader(data); ReadPrimitiveMap[float64, int32](r) != nil || !failed(r) {
		t.Fatalf("ReadPrimitiveMap: %v", r.Err())
	}
	var m map[float64]int32
	if err := Unmarshal(data, &m); err == nil {
		t.Fatal("struct tags accepted two NaN keys")
	}
	ws := NewWriter(0)
	writeSlice(ws, keys, (*Writer).F64)
	if r := NewReader(ws.Bytes()); readSet(r, 8, (*Reader).F64) != nil || !failed(r) {
		t.Fatalf("readSet: %v", r.Err())
	}
	// One NaN is fine.
	w = NewWriter(0)
	writeEntries(w, []Entry[float64, int32]{{1, 0}, {math.NaN(), 1}}, (*Writer).F64, (*Writer).I32)
	if r := NewReader(w.Bytes()); len(ReadPrimitiveMap[float64, int32](r)) != 2 || r.Err() != nil {
		t.Fatalf("one NaN: %v", r.Err())
	}
}

// TestUniqueNullableSlots: a set of T? (CheckUniqueValues of NullableSlots) is compared as .NET's Nullable<T>: two
// nulls are equal, a null and a zero are not, the values present as numbers are (two NaNs equal, -0 equal to 0),
// and what an absent slot holds in Value is no key. Small and large sets (pair by pair, the table, the bitmap of
// narrow keys' wider copies), and slots of a value that is no number.
func TestUniqueNullableSlots(t *testing.T) {
	accepted := func(v any, r *Reader, got bool) {
		t.Helper()
		if !got || r.Err() != nil {
			t.Fatalf("%v: rejected (%v)", v, r.Err())
		}
	}
	rejected := func(what string, r *Reader, got bool) {
		t.Helper()
		var e *Error
		if got || !errors.As(r.Err(), &e) || e.Code != CodeDuplicateKey {
			t.Fatalf("%s: accepted (%v)", what, r.Err())
		}
	}
	for _, n := range []int{2, 3, 16, 17, 18, 300, 5000} {
		ints := make([]NullableSlot[int32], n)
		for i := range ints {
			ints[i] = NullableSlotOf(int32(i - 1)) // 0 among them
		}
		r := NewReader(nil)
		accepted(n, r, CheckUniqueValues(r, slices.Clone(ints)) != nil)
		// One null, beside the value 0 and holding a value of the set where it is absent.
		v := slices.Clone(ints)
		v[n-1] = NullableSlot[int32]{Value: 0}
		r = NewReader(nil)
		accepted(n, r, CheckUniqueValues(r, v) != nil)
		if n > 2 {
			v[n-2] = NullableSlot[int32]{Value: 7}
			r = NewReader(nil)
			rejected("null twice", r, CheckUniqueValues(r, v) != nil)
			v = slices.Clone(ints)
			v[n-1] = v[1]
			r = NewReader(nil)
			rejected("a value twice", r, CheckUniqueValues(r, v) != nil)
		}
		// Every size of number, as a set's elements and as a dictionary's keys.
		bytes, longs, floats := make([]NullableSlot[uint8], min(n, 200)), make([]NullableSlot[int64], n), make([]NullableSlot[float64], n)
		keys := make([]Entry[NullableSlot[int16], int32], n)
		for i := range longs {
			longs[i], floats[i] = NullableSlotOf(int64(i)<<33), NullableSlotOf(float64(i)+0.5)
			keys[i].Key = NullableSlotOf(int16(i))
		}
		for i := range bytes {
			bytes[i] = NullableSlotOf(uint8(i))
		}
		longs[0], floats[0], bytes[0], keys[0].Key = NullableSlot[int64]{}, NullableSlot[float64]{}, NullableSlot[uint8]{}, NullableSlot[int16]{}
		r = NewReader(nil)
		accepted("longs", r, CheckUniqueValues(r, slices.Clone(longs)) != nil)
		accepted("floats", r, CheckUniqueValues(r, slices.Clone(floats)) != nil)
		accepted("bytes", r, CheckUniqueValues(r, slices.Clone(bytes)) != nil)
		accepted("keys", r, CheckUniqueKeys(r, slices.Clone(keys)) != nil)
		longs[n-1], bytes[len(bytes)-1], keys[n-1].Key = longs[n/2], bytes[len(bytes)/2], keys[n/2].Key
		if n > 2 {
			r = NewReader(nil)
			rejected("a long twice", r, CheckUniqueValues(r, longs) != nil)
			r = NewReader(nil)
			rejected("a byte twice", r, CheckUniqueValues(r, bytes) != nil)
			r = NewReader(nil)
			rejected("a key twice", r, CheckUniqueKeys(r, keys) != nil)
		}
		for _, pair := range [][2]float64{{math.NaN(), math.Float64frombits(0x7FF0000000000001)}, {0, math.Copysign(0, -1)}} {
			f := slices.Clone(floats)
			f[n-1] = NullableSlotOf(pair[0])
			r = NewReader(nil)
			accepted(pair[0], r, CheckUniqueValues(r, slices.Clone(f)) != nil)
			if n > 2 {
				f[1] = NullableSlotOf(pair[1])
				r = NewReader(nil)
				rejected("equal floats", r, CheckUniqueValues(r, f) != nil)
			}
		}
	}
	// A slot of a value that is no number: Go's comparison of the slots the reader returns.
	wide := []NullableSlot[Int128]{NullableSlotOf(Int128{Lo: 1}), {}, NullableSlotOf(Int128{Hi: 1})}
	r := NewReader(nil)
	accepted("Int128 slots", r, CheckUniqueValues(r, slices.Clone(wide)) != nil)
	rejected("an Int128 twice", r, CheckUniqueValues(r, append(wide, wide[2])) != nil)
	r = NewReader(nil)
	rejected("an Int128 null twice", r, CheckUniqueValues(r, append(wide, NullableSlot[Int128]{})) != nil)
}
