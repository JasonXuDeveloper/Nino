package nino

import (
	"bytes"
	"cmp"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"math"
	"reflect"
	"slices"
	"strings"
	"testing"
)

// Spec appendix A.1.
type tagSmall struct {
	A int32   `nino:"0"`
	B *string `nino:"1"`
}

func (tagSmall) NinoLayout() string {
	return "format=Positional; header=Presence; trackReferences=false; raw=false; id=0xF8B7D639; members=A:int:raw(4);B:string:string"
}

// Spec appendix A.3, keyed.
type tagKeyed struct {
	ID    int32   `nino:"Id"`
	Name  *string `nino:"Name,former=Title"`
	Score int64   `nino:"Score"`
}

func (tagKeyed) NinoLayout() string {
	return "format=Keyed; header=Presence; trackReferences=false; raw=false; id=0xA333A1B0; members=Id:int:raw(4):key=0x98C41948;Name:string:string:key=0x3085B3E2:former=0x93A29D95;Score:long:raw(8):key=0x044AB14D"
}

// The same type with no layout: keys are the hashes of the names.
type tagKeyedBare struct {
	Score int64   `nino:"Score"`
	ID    int32   `nino:"Id"`
	Name  *string `nino:"Name,former=Title"`
}

// Spec appendix A.3, version tolerant.
type tagTolLeaf struct {
	A int32 `nino:"0"`
	B int32 `nino:"1"`
}

func (tagTolLeaf) NinoLayout() string { return "format=VersionTolerant; id=0x2B463077" }

type tagTolOnlyA struct {
	A int32 `nino:"0"`
}

func (tagTolOnlyA) NinoLayout() string { return "format=VersionTolerant" }

type tagTolBase struct {
	A int32
}

func (tagTolBase) NinoLayout() string {
	return "format=VersionTolerant; header=TypeId; id=0x9A63F3D2"
}

func str(s string) *string { return &s }

func mustHex(t *testing.T, s string) []byte {
	t.Helper()
	b, err := hex.DecodeString(strings.ReplaceAll(s, " ", ""))
	if err != nil {
		t.Fatal(err)
	}
	return b
}

func bothModes(t *testing.T, f func(t *testing.T)) {
	for _, fast := range []bool{true, false} {
		name := "safe"
		if fast {
			name = "unsafe"
		}
		t.Run(name, func(t *testing.T) {
			prev := unsafeAccess.Load()
			unsafeAccess.Store(fast)
			defer unsafeAccess.Store(prev)
			f(t)
		})
	}
}

func TestTagSpecExamples(t *testing.T) {
	bothModes(t, func(t *testing.T) {
		check := func(name string, v any, want string) {
			t.Helper()
			got, err := Marshal(v)
			if err != nil {
				t.Fatalf("%s: %v", name, err)
			}
			if w := mustHex(t, want); !bytes.Equal(got, w) {
				t.Fatalf("%s:\n got %X\nwant %X", name, got, w)
			}
			back := reflect.New(reflect.TypeOf(v))
			if err := UnmarshalExact(got, back.Interface()); err != nil {
				t.Fatalf("%s: read back: %v", name, err)
			}
			if !reflect.DeepEqual(back.Elem().Interface(), v) {
				t.Fatalf("%s: read back %#v, want %#v", name, back.Elem().Interface(), v)
			}
		}
		check("A.1", &tagSmall{A: 1, B: str("a")}, "01 01000000 0361")
		check("A.1 null", (*tagSmall)(nil), "00")
		keyed := "01 26000000 4819C498 04000000 01000000 E2B38530 02000000 036E 4DB14A04 08000000 0200000000000000"
		check("A.3 keyed", &tagKeyed{ID: 1, Name: str("n"), Score: 2}, keyed)
		check("A.3 keyed null name", &tagKeyed{ID: 1, Score: 2},
			"01 25000000 4819C498 04000000 01000000 E2B38530 01000000 00 4DB14A04 08000000 0200000000000000")
		check("A.3 tolerant", &tagTolLeaf{A: 1, B: 7}, "01 08000000 01000000 07000000")
		check("open class", &tagTolBase{A: 1}, "D2F3639A 04000000 01000000")

		// Without a layout the keys are recomputed, and the write order is the fields'.
		var bare *tagKeyedBare
		if err := Unmarshal(mustHex(t, keyed), &bare); err != nil || bare.ID != 1 || *bare.Name != "n" || bare.Score != 2 {
			t.Fatalf("bare keyed: %v %+v", err, bare)
		}
		// A former key reads into the member.
		former := mustHex(t, keyed)
		copy(former[17:], mustHex(t, "959DA293"))
		var k *tagKeyed
		if err := Unmarshal(former, &k); err != nil || *k.Name != "n" {
			t.Fatalf("former key: %v", err)
		}
		// A repeated key fails.
		dup := mustHex(t, "01 18000000 4819C498 04000000 01000000 4819C498 04000000 02000000")
		if err := Unmarshal(dup, &k); !errors.Is(err, ErrDuplicateKey) {
			t.Fatalf("repeated key: %v", err)
		}
		// A TolBase reader skips B.
		var base *tagTolOnlyA
		if err := Unmarshal(mustHex(t, "01 08000000 01000000 07000000"), &base); err != nil || base.A != 1 {
			t.Fatalf("tolerant skip: %v", err)
		}
	})
}

// Every kind of field, round-tripped, and checked against the hand-written calls.
type tagEnum int16

type tagRaw struct {
	A uint8
	B int64
}

// tagRawStruct declares itself a struct: a pointer to it is a Nullable.
type tagRawStruct tagRaw

func (tagRawStruct) NinoLayout() string { return "header=None" }

type tagLabel struct {
	Name   string `nino:"0"`
	Weight int32  `nino:"1"`
}

type tagAll struct {
	Flag    bool                    `nino:"0"`
	I8      int8                    `nino:"1"`
	U16     uint16                  `nino:"2"`
	F32     float32                 `nino:"3"`
	F64     float64                 `nino:"4"`
	Enum    tagEnum                 `nino:"5"`
	Dec     Decimal                 `nino:"6"`
	Guid    Guid                    `nino:"7"`
	When    DateTime                `nino:"8"`
	Off     DateTimeOffset          `nino:"9"`
	Text    string                  `nino:"10"`
	Utf     *string                 `nino:"11,utf8"`
	Bytes   []byte                  `nino:"12"`
	Ints    []int32                 `nino:"13"`
	Bools   []bool                  `nino:"14"`
	Raw     tagRaw                  `nino:"15"`
	Raws    []tagRaw                `nino:"16"`
	Label   tagLabel                `nino:"17"`
	OptInt  *int32                  `nino:"18"`
	OptRaw  *tagRaw                 `nino:"19"`
	Stride  []NullableSlot[int32]   `nino:"20"`
	Map     map[string]int32        `nino:"21"`
	Set     map[int32]struct{}      `nino:"22"`
	Pairs   []Entry[int32, *string] `nino:"23"`
	Small   *tagSmall               `nino:"24"`
	OptVec  *tagRawStruct           `nino:"25"`
	Skipped int                     `nino:"-"`
	//lint:ignore U1000 an unexported field the tag path must ignore
	hidden int
}

func writeAllByHand(w *Writer, v *tagAll) {
	w.Present(true)
	w.Bool(v.Flag)
	w.I8(v.I8)
	w.U16(v.U16)
	w.F32(v.F32)
	w.F64(v.F64)
	w.I16(int16(v.Enum))
	w.Decimal(v.Dec)
	w.Guid(v.Guid)
	w.DateTime(v.When)
	w.DateTimeOffset(v.Off)
	w.String(v.Text)
	w.UTF8Ptr(v.Utf)
	w.ByteArray(v.Bytes)
	WritePrimitives(w, v.Ints)
	WriteBools(w, v.Bools)
	rawOf := func(r tagRaw) { w.U8(r.A); w.ExtendZero(7); w.I64(r.B) }
	rawOf(v.Raw)
	w.Length(len(v.Raws))
	for _, r := range v.Raws {
		rawOf(r)
	}
	w.String(v.Label.Name)
	w.I32(v.Label.Weight)
	if w.Present(v.OptInt != nil); v.OptInt != nil {
		w.I32(*v.OptInt)
	}
	// Without a layout saying header=None, a pointer to a struct is a class: its members, no padding.
	if w.Present(v.OptRaw != nil); v.OptRaw != nil {
		w.U8(v.OptRaw.A)
		w.I64(v.OptRaw.B)
	}
	w.Length(len(v.Stride))
	for _, e := range v.Stride {
		if !e.HasValue {
			w.ExtendZero(8)
		} else {
			w.U8(1)
			w.ExtendZero(3)
			w.I32(e.Value)
		}
	}
	w.Length(len(v.Map)) // one key: no order to choose
	for k, x := range v.Map {
		w.String(k)
		w.I32(x)
	}
	w.Length(len(v.Set))
	for k := range v.Set {
		w.I32(k)
	}
	writeEntries(w, v.Pairs, (*Writer).I32, (*Writer).StringPtr)
	if w.Present(v.Small != nil); v.Small != nil {
		w.I32(v.Small.A)
		w.StringPtr(v.Small.B)
	}
	if w.Present(v.OptVec != nil); v.OptVec != nil {
		rawOf(tagRaw(*v.OptVec))
	}
}

func sampleAll() *tagAll {
	seven := int32(7)
	return &tagAll{
		Flag: true, I8: -2, U16: 0xBEEF, F32: math.Float32frombits(0x7F800001), F64: -0.5, Enum: -3,
		Dec: Decimal{Flags: 1 << 16, Lo: 15}, Guid: Guid{1, 2, 3}, When: 0x48DC0B3F7ABFC080,
		Off: DateTimeOffset{UtcTicks: 638000000000000000, OffsetMinutes: -60}, Text: "héllo", Utf: str("é😀"),
		Bytes: []byte{1, 2, 3}, Ints: []int32{1, -1, 1 << 30}, Bools: []bool{true, false},
		Raw: tagRaw{1, 2}, Raws: []tagRaw{{3, 4}, {5, 6}}, Label: tagLabel{"x", 9}, OptInt: &seven,
		OptRaw: &tagRaw{7, 8}, OptVec: &tagRawStruct{9, 10}, Stride: []NullableSlot[int32]{NullableSlotOf(seven), {}}, Map: map[string]int32{"k": 1},
		Set: map[int32]struct{}{5: {}}, Pairs: []Entry[int32, *string]{{1, str("a")}, {2, nil}},
		Small: &tagSmall{A: 1, B: str("b")}, Skipped: 99,
	}
}

func TestTagAllKinds(t *testing.T) {
	bothModes(t, func(t *testing.T) {
		v := sampleAll()
		got, err := Marshal(v)
		if err != nil {
			t.Fatal(err)
		}
		want, err := Serialize(v, writeAllByHand)
		if err != nil {
			t.Fatal(err)
		}
		if !bytes.Equal(got, want) {
			t.Fatalf("\n got %X\nwant %X", got, want)
		}
		var back *tagAll
		if err := UnmarshalExact(got, &back); err != nil {
			t.Fatal(err)
		}
		v.Skipped = 0
		if math.Float32bits(back.F32) != 0x7F800001 {
			t.Fatalf("signaling NaN: %08X", math.Float32bits(back.F32))
		}
		back.F32, v.F32 = 0, 0
		if !reflect.DeepEqual(back, v) {
			t.Fatalf("read back\n%+v\nwant\n%+v", back, v)
		}
		// Every truncation fails cleanly, never panics, and leaves the target alone.
		for n := 0; n < len(got); n++ {
			keep := back
			if err := Unmarshal(got[:n], &back); err == nil {
				t.Fatalf("truncated to %d: no error", n)
			}
			if back != keep {
				t.Fatal("a failed Unmarshal changed its target")
			}
		}
	})
}

// Self-nesting without a class body counts with EnterStruct, and a chain of classes defers like generated code.
type tagTree struct {
	Kids []tagTree `nino:"0"`
}

type tagChain struct {
	Value int32     `nino:"0"`
	Next  *tagChain `nino:"1"`
}

type tagRecordChain struct {
	Value int32           `nino:"0"`
	Next  *tagRecordChain `nino:"1"`
}

func (tagRecordChain) NinoLayout() string { return "deferrable=false" }

// Structs that hold themselves through a class that is never deferred and through a pointer, and collections of
// themselves, one with a pair in between.
type tagHook struct {
	Next *tagCoupling `nino:"0"`
}

func (tagHook) NinoLayout() string { return "header=None" }

type tagCoupling struct {
	Hook tagHook `nino:"0"`
}

func (tagCoupling) NinoLayout() string { return "deferrable=false" }

type tagMaybe struct {
	Next []*tagMaybe `nino:"0"`
}

func (tagMaybe) NinoLayout() string { return "header=None" }

// Structs with an open slot in one level of tagWrap: a class behind a type id, and a type argument.
type tagOpen struct {
	Value *tagOpenClass `nino:"0"`
}

func (tagOpen) NinoLayout() string { return "header=None" }

type tagOpenClass struct {
	Value int32 `nino:"0"`
}

func (tagOpenClass) NinoLayout() string { return "header=TypeId; id=0x4D" }

type tagPair[T any] struct {
	Value T `nino:"0"`
}

func (tagPair[T]) NinoLayout() string { return "header=None" }

type tagWrap[T any] struct {
	Inner []tagWrap[T] `nino:"0"`
	Leaf  T            `nino:"1"`
}

func (tagWrap[T]) NinoLayout() string { return "header=None" }

type tagGroves []tagGroves

type tagMapGroves []map[string]tagMapGroves

type tagEntries []Entry[int32, tagEntries]

// TestTagDepthLimits: what counts is what .NET counts, whichever of the types is asked for first. Each level is the
// same bytes before the next, and last is the innermost value.
func TestTagDepthLimits(t *testing.T) {
	null := []byte{255, 255, 255, 255}
	key, err := Marshal("k")
	if err != nil {
		t.Fatal(err)
	}
	one := []byte{1, 0, 0, 0}
	present := append(append([]byte(nil), one...), 1)
	pair := append(append([]byte(nil), one...), 7, 0, 0, 0)
	maps := append(append(append([]byte(nil), one...), one...), key...)
	cases := []struct {
		name        string
		target      func() any
		header      []byte
		level, last []byte
		limit       int
	}{
		{"struct", func() any { return new(tagTree) }, nil, one, null, 512},
		{"list of structs", func() any { return new([]tagTree) }, one, one, null, 512},
		{"optional struct", func() any { return new(tagMaybe) }, nil, present, null, 512},
		{"list of optional structs", func() any { return new([]*tagMaybe) }, present, present, null, 512},
		{"through a class", func() any { return new(tagHook) }, nil, []byte{1}, []byte{0}, 256},
		{"class first", func() any { return new(*tagCoupling) }, []byte{1}, []byte{1}, []byte{0}, 256},
		{"collection", func() any { return new(tagGroves) }, nil, one, null, 512},
		{"collection of maps", func() any { return new(tagMapGroves) }, nil, maps, null, 512},
		{"map of collections", func() any { return new(map[string]tagMapGroves) }, maps[4:], maps, null, 512},
		{"collection of pairs", func() any { return new(tagEntries) }, nil, pair, null, 512},
	}
	bothModes(t, func(t *testing.T) {
		for _, c := range cases {
			// Built anew from this type: which one a build meets first must not matter.
			for i := range caches {
				caches[i].codecs.Range(func(k, _ any) bool { caches[i].codecs.Delete(k); return true })
				caches[i].plans = nil
			}
			data := func(depth int) []byte {
				b := append([]byte(nil), c.header...)
				for i := 1; i < depth; i++ {
					b = append(b, c.level...)
				}
				return append(b, c.last...)
			}
			v := c.target()
			if err := UnmarshalExact(data(c.limit), v); err != nil {
				t.Fatalf("%s, %d levels: %v", c.name, c.limit, err)
			}
			got, err := Marshal(reflect.ValueOf(v).Elem().Interface())
			if err != nil || !bytes.Equal(got, data(c.limit)) {
				t.Fatalf("%s, %d levels written back: %v", c.name, c.limit, err)
			}
			if err := UnmarshalExact(data(c.limit+1), c.target()); !errors.Is(err, ErrTooDeep) {
				t.Fatalf("%s, %d levels: %v", c.name, c.limit+1, err)
			}
		}
	})
	hook := tagHook{}
	for i := 0; i < 256; i++ {
		hook = tagHook{Next: &tagCoupling{Hook: hook}}
	}
	if _, err := Marshal(hook); !errors.Is(err, ErrTooDeep) {
		t.Fatalf("257 structs with a class between each: %v", err)
	}
}

// TestTagOpenSlotsCount: a struct with an open slot is a level of its own wherever it is, and one that only holds a
// string is none.
func TestTagOpenSlotsCount(t *testing.T) {
	limit := func(read func(data []byte) error, leaf []byte) int {
		for depth := 1; ; depth++ {
			var b []byte
			for i := 1; i < depth; i++ {
				b = append(b, 1, 0, 0, 0)
			}
			b = append(b, 0, 0, 0, 0)
			for i := 0; i < depth; i++ {
				b = append(b, leaf...)
			}
			if err := read(b); err != nil {
				if !errors.Is(err, ErrTooDeep) {
					t.Fatal(err)
				}
				return depth - 1
			}
		}
	}
	null, noText := []byte{0, 0, 0, 0}, []byte{0}
	if got := limit(func(b []byte) error { return UnmarshalExact(b, new(tagWrap[string])) }, noText); got != 512 {
		t.Errorf("a string at the bottom: %d levels", got)
	}
	if got := limit(func(b []byte) error { return UnmarshalExact(b, new(tagWrap[tagOpen])) }, null); got != 511 {
		t.Errorf("a class behind a type id at the bottom: %d levels", got)
	}
	if got := limit(func(b []byte) error { return UnmarshalExact(b, new(tagWrap[tagPair[string]])) }, noText); got != 511 {
		t.Errorf("a generic struct at the bottom: %d levels", got)
	}
}

// A class whose layout says it holds itself: the layout is checked while its own codec is being built.
type tagSelf struct {
	Next *tagSelf `nino:"0"`
}

func (tagSelf) NinoLayout() string { return "members=Next:Self:type(Self)" }

func TestTagLayoutOfTypeHoldingItself(t *testing.T) {
	bothModes(t, func(t *testing.T) {
		if got, err := Marshal(&tagSelf{Next: &tagSelf{}}); err != nil || !bytes.Equal(got, []byte{1, 1, 0}) {
			t.Fatalf("%v %v", got, err)
		}
	})
}

// The types of SelfNestingCollectionTests.cs, each with the layout .NET publishes for it: collections of themselves, and
// structs that reach themselves through one, a nullable or each other.
type (
	tagSelfTree   []tagSelfTree
	tagSelfMap    map[string]tagSelfMap
	tagSelfIntMap map[int32]tagSelfIntMap
	tagSelfArrays [][]tagSelfArrays

	tagSelfNestingHolder struct {
		T tagSelfTree `nino:"0"`
		D tagSelfMap  `nino:"1"`
	}
	tagSelfNestingKinds struct {
		Set        tagSelfTree   `nino:"0"`
		Queue      tagSelfTree   `nino:"1"`
		Stack      tagSelfTree   `nino:"2"`
		Linked     tagSelfTree   `nino:"3"`
		Sorted     tagSelfIntMap `nino:"4"`
		Concurrent tagSelfIntMap `nino:"5"`
		Arrays     tagSelfArrays `nino:"6"`
	}
	tagSelfArrayStruct struct {
		Items []tagSelfArrayStruct `nino:"0"`
	}
	tagSelfMapStruct struct {
		Items map[int32]tagSelfMapStruct `nino:"0"`
	}
	tagSelfNullableStruct struct {
		Items []*tagSelfNullableStruct `nino:"0"`
	}
	tagSelfObservableStruct struct {
		Items []tagSelfObservableStruct `nino:"0"`
	}
	tagSelfPairA struct {
		Items []tagSelfPairB `nino:"0"`
	}
	tagSelfPairB struct {
		Items []tagSelfPairA `nino:"0"`
	}
	tagSelfStructHolder struct {
		Struct tagSelfArrayStruct  `nino:"0"`
		Maybe  *tagSelfArrayStruct `nino:"1"`
	}
)

const (
	tagSelfClass  = "format=VersionTolerant; header=Presence; trackReferences=false; raw=false; deferrable=true; "
	tagSelfStruct = "format=VersionTolerant; header=None; trackReferences=false; raw=false; deferrable=false; "
)

func (tagSelfNestingHolder) NinoLayout() string {
	return tagSelfClass + "id=0x516058A0; members=T:Nino.UnitTests.SelfTree:seq(type(Nino.UnitTests.SelfTree));" +
		"D:Nino.UnitTests.SelfMap:map(string,type(Nino.UnitTests.SelfMap))"
}

func (tagSelfNestingKinds) NinoLayout() string {
	return tagSelfClass + "id=0xD69968BB; members=Set:Nino.UnitTests.SelfSet:seq(type(Nino.UnitTests.SelfSet));" +
		"Queue:Nino.UnitTests.SelfQueue:seq(type(Nino.UnitTests.SelfQueue));" +
		"Stack:Nino.UnitTests.SelfStack:seq(type(Nino.UnitTests.SelfStack));" +
		"Linked:Nino.UnitTests.SelfLinked:seq(type(Nino.UnitTests.SelfLinked));" +
		"Sorted:Nino.UnitTests.SelfSorted:map(raw(4),type(Nino.UnitTests.SelfSorted));" +
		"Concurrent:Nino.UnitTests.SelfConcurrent:map(raw(4),type(Nino.UnitTests.SelfConcurrent));" +
		"Arrays:Nino.UnitTests.SelfArrays:seq(seq(type(Nino.UnitTests.SelfArrays)))"
}

func (tagSelfArrayStruct) NinoLayout() string {
	return tagSelfStruct + "id=0x3CD3CDD2; members=Items:Nino.UnitTests.SelfArrayStruct[]:seq(type(Nino.UnitTests.SelfArrayStruct))"
}

func (tagSelfMapStruct) NinoLayout() string {
	return tagSelfStruct + "id=0xBA99F6BF; members=Items:System.Collections.Generic.Dictionary<int, Nino.UnitTests.SelfMapStruct>:" +
		"map(raw(4),type(Nino.UnitTests.SelfMapStruct))"
}

func (tagSelfNullableStruct) NinoLayout() string {
	return tagSelfStruct + "id=0xA26A3BBA; members=Items:System.Collections.Generic.List<System.Nullable<Nino.UnitTests.SelfNullableStruct>>:" +
		"seq(nullable(type(Nino.UnitTests.SelfNullableStruct)))"
}

func (tagSelfObservableStruct) NinoLayout() string {
	return tagSelfStruct + "id=0x0EEC7D1E; members=Items:System.Collections.ObjectModel.ObservableCollection<Nino.UnitTests.SelfObservableStruct>:" +
		"seq(type(Nino.UnitTests.SelfObservableStruct))"
}

func (tagSelfPairA) NinoLayout() string {
	return tagSelfStruct + "id=0xE3B038EF; members=Items:System.Collections.Generic.List<Nino.UnitTests.SelfPairB>:seq(type(Nino.UnitTests.SelfPairB))"
}

func (tagSelfPairB) NinoLayout() string {
	return tagSelfStruct + "id=0x71A8EFF4; members=Items:System.Collections.Generic.List<Nino.UnitTests.SelfPairA>:seq(type(Nino.UnitTests.SelfPairA))"
}

func (tagSelfStructHolder) NinoLayout() string {
	return tagSelfClass + "id=0x8C8EFBBB; members=Struct:Nino.UnitTests.SelfArrayStruct:type(Nino.UnitTests.SelfArrayStruct);" +
		"Maybe:System.Nullable<Nino.UnitTests.SelfArrayStruct>:nullable(type(Nino.UnitTests.SelfArrayStruct))"
}

// Each type is the first its cache builds, so that each is once the type in progress when its layout names it. The
// bytes are .NET's.
func TestTagLayoutsOfSelfNestingTypes(t *testing.T) {
	array := func(items ...tagSelfArrayStruct) tagSelfArrayStruct { return tagSelfArrayStruct{items} }
	maybe := array(array())
	for _, c := range []struct {
		value any
		want  string
	}{
		{&tagSelfNestingHolder{T: tagSelfTree{{{}}}, D: tagSelfMap{"a": {}}},
			"011600000001000000010000000000000001000000036100000000"},
		{&tagSelfNestingKinds{Set: tagSelfTree{{}}, Queue: tagSelfTree{}, Stack: tagSelfTree{}, Linked: tagSelfTree{},
			Sorted: tagSelfIntMap{1: {}}, Concurrent: tagSelfIntMap{2: {}}, Arrays: tagSelfArrays{{{}, nil}}},
			"013C0000000100000000000000000000000000000000000000010000000100000000000000010000000200000000000000" +
				"010000000200000000000000FFFFFFFF"},
		{array(array(array())), "14000000010000000C0000000100000004000000FFFFFFFF"},
		{tagSelfMapStruct{map[int32]tagSelfMapStruct{7: {map[int32]tagSelfMapStruct{7: {}}}}},
			"1C000000010000000700000010000000010000000700000004000000FFFFFFFF"},
		{tagSelfNullableStruct{[]*tagSelfNullableStruct{{[]*tagSelfNullableStruct{{}, nil}}, nil}},
			"1800000002000000010E000000020000000104000000FFFFFFFF0000"},
		{tagSelfObservableStruct{[]tagSelfObservableStruct{{}}}, "0C0000000100000004000000FFFFFFFF"},
		{tagSelfPairA{[]tagSelfPairB{{[]tagSelfPairA{{}}}}}, "14000000010000000C0000000100000004000000FFFFFFFF"},
		{tagSelfPairB{[]tagSelfPairA{{[]tagSelfPairB{{}}}}}, "14000000010000000C0000000100000004000000FFFFFFFF"},
		{&tagSelfStructHolder{maybe, &maybe},
			"01210000000C0000000100000004000000FFFFFFFF010C0000000100000004000000FFFFFFFF"},
	} {
		typ := reflect.TypeOf(c.value)
		t.Run(typ.String(), func(t *testing.T) {
			bothModes(t, func(t *testing.T) {
				caches = [2]planCache{}
				got, err := Marshal(c.value)
				if want := mustHex(t, c.want); err != nil || !bytes.Equal(got, want) {
					t.Fatalf("%v\n got %x\nwant %x", err, got, want)
				}
				caches = [2]planCache{}
				back := reflect.New(typ)
				if err := UnmarshalExact(got, back.Interface()); err != nil || !reflect.DeepEqual(back.Elem().Interface(), c.value) {
					t.Fatalf("read back: %v %+v", err, back.Elem())
				}
			})
		})
	}
}

// Each level wraps the value once more; the last one that is read and written, and the first refused. The structs'
// limits are .NET's. A collection of itself in a class ends one level before .NET's 511: the struct tags count its
// outermost value beside the class's body, .NET does not.
func TestTagSelfNestingLimit(t *testing.T) {
	tree, dictTree := tagSelfTree{}, tagSelfMap{}
	array, dict, nullable, pair := tagSelfArrayStruct{}, tagSelfMapStruct{}, tagSelfNullableStruct{}, tagSelfPairA{}
	for _, c := range []struct {
		name  string
		wrap  func()
		value func() any
		limit int
	}{
		{"array", func() { array = tagSelfArrayStruct{[]tagSelfArrayStruct{array}} }, func() any { return array }, 511},
		{"map", func() { dict = tagSelfMapStruct{map[int32]tagSelfMapStruct{7: dict}} }, func() any { return dict }, 511},
		{"nullable", func() {
			inner := nullable
			nullable = tagSelfNullableStruct{[]*tagSelfNullableStruct{&inner}}
		}, func() any { return nullable }, 511},
		{"pair", func() { pair = tagSelfPairA{[]tagSelfPairB{{[]tagSelfPairA{pair}}}} }, func() any { return pair }, 255},
		{"tree", func() { tree = tagSelfTree{tree} }, func() any { return &tagSelfNestingHolder{T: tree} }, 510},
		{"map tree", func() { dictTree = tagSelfMap{"k": dictTree} }, func() any {
			return &tagSelfNestingHolder{D: dictTree}
		}, 510},
	} {
		for i := 0; i < c.limit; i++ {
			c.wrap()
		}
		legal := c.value()
		c.wrap()
		tooDeep := c.value()
		t.Run(c.name, func(t *testing.T) {
			bothModes(t, func(t *testing.T) {
				data, err := Marshal(legal)
				if err != nil {
					t.Fatalf("%d levels: %v", c.limit, err)
				}
				back := reflect.New(reflect.TypeOf(legal))
				if err := UnmarshalExact(data, back.Interface()); err != nil || !reflect.DeepEqual(back.Elem().Interface(), legal) {
					t.Fatalf("reading %d levels: %v", c.limit, err)
				}
				if _, err := Marshal(tooDeep); !errors.Is(err, ErrTooDeep) {
					t.Fatalf("writing %d levels: %v", c.limit+1, err)
				}
			})
		})
	}
}

func TestTagDepth(t *testing.T) {
	bothModes(t, func(t *testing.T) {
		// 600 nested struct bodies: past MaxDepth.
		deep := mustHex(t, "")
		for i := 0; i < 600; i++ {
			deep = append(deep, 1, 0, 0, 0)
		}
		deep = append(deep, 0, 0, 0, 0)
		var tree tagTree
		if err := Unmarshal(deep, &tree); !errors.Is(err, ErrTooDeep) {
			t.Fatalf("deep tree: %v", err)
		}
		// A long chain round-trips, with the bytes of the hand-written codec (deferral past 128).
		var head *tagChain
		for i := 1000; i > 0; i-- {
			head = &tagChain{Value: int32(i), Next: head}
		}
		got, err := Marshal(head)
		if err != nil {
			t.Fatal(err)
		}
		var cls Class[tagChain]
		cls = Class[tagChain]{Deferrable: true,
			Read:  func(r *Reader, v *tagChain) { v.Value = r.I32(); v.Next = ReadSealed(r, &cls) },
			Write: func(w *Writer, v *tagChain) { w.I32(v.Value); WriteSealed(w, v.Next, &cls) }}
		want, _ := Serialize(head, func(w *Writer, v *tagChain) { WriteSealed(w, v, &cls) })
		if !bytes.Equal(got, want) {
			t.Fatal("chain bytes differ from the hand-written codec's")
		}
		var back *tagChain
		if err := UnmarshalExact(got, &back); err != nil {
			t.Fatal(err)
		}
		n := 0
		for p := back; p != nil; p = p.Next {
			n++
			if p.Value != int32(n) {
				t.Fatalf("node %d holds %d", n, p.Value)
			}
		}
		if n != 1000 {
			t.Fatalf("%d nodes", n)
		}
		// A record chain is never deferred: 512 bodies nest, 513 fail.
		build := func(n int) *tagRecordChain {
			var h *tagRecordChain
			for i := 0; i < n; i++ {
				h = &tagRecordChain{Value: int32(i), Next: h}
			}
			return h
		}
		if _, err := Marshal(build(512)); err != nil {
			t.Fatalf("512 records: %v", err)
		}
		if _, err := Marshal(build(513)); !errors.Is(err, ErrTooDeep) {
			t.Fatalf("513 records: %v", err)
		}
	})
}

// Polymorphism through registered types.
type tagAnimal interface{ isAnimal() }

type tagDog struct {
	Name  string `nino:"0"`
	Bones int32  `nino:"1"`
}

func (tagDog) NinoLayout() string { return "header=TypeId; id=0x11111111" }
func (*tagDog) isAnimal()         {}

type tagCat struct {
	Lives int32 `nino:"0"`
}

func (*tagCat) NinoTypeID() int32 { return 0x22222222 }
func (*tagCat) isAnimal()         {}

type tagVec struct{ X, Y float32 }

func (tagVec) NinoTypeID() int32 { return 0x33333333 }

type tagZoo struct {
	Star    tagAnimal   `nino:"0"`
	Animals []tagAnimal `nino:"1"`
	Any     any         `nino:"2"`
}

type tagNotRegistered struct{}

func (*tagNotRegistered) isAnimal() {}

// tagUnmapped has an id and a field tags cannot map.
type tagUnmapped struct{ Count int }

func (*tagUnmapped) NinoTypeID() int32 { return 0x55555555 }
func (*tagUnmapped) isAnimal()         {}

type tagBird struct{ Eggs int32 }

func (*tagBird) NinoTypeID() int32 { return 0x66666666 }
func (*tagBird) isAnimal()         {}

// TestTagRegisterErrors registers a type among values that cannot be: it is registered, and the error has the reason
// of each of the others, which writing one gives too.
func TestTagRegisterErrors(t *testing.T) {
	err := Register(nil, int32(1), (*tagNotRegistered)(nil), (*tagUnmapped)(nil), (*tagBird)(nil))
	var te *TagError
	if !errors.As(err, &te) {
		t.Fatalf("%v, want a TagError", err)
	}
	for _, want := range []string{"Register(nil)", "only structs", "no type id", "tagUnmapped.Count: "} {
		if !strings.Contains(err.Error(), want) {
			t.Errorf("%v\nwant %q too", err, want)
		}
	}
	got, err := Marshal(&tagZoo{Star: &tagBird{2}})
	if want := mustHex(t, "01 66666666 02000000 FFFFFFFF 00000000"); err != nil || !bytes.Equal(got, want) {
		t.Fatalf("%X, %v; want %X", got, err, want)
	}
	_, err = Marshal(&tagZoo{Star: &tagUnmapped{}})
	if !errors.Is(err, ErrUnknownType) || !strings.Contains(err.Error(), "tagUnmapped.Count: ") {
		t.Fatalf("writing a type tags cannot map: %v", err)
	}
}

func TestTagPolymorphism(t *testing.T) {
	if err := Register((*tagDog)(nil), (*tagCat)(nil), tagVec{}); err != nil {
		t.Fatal(err)
	}
	if err := Register((*tagDog)(nil)); err != nil {
		t.Fatalf("registering again: %v", err)
	}
	if err := RegisterID(0x11111111, (*tagCat)(nil)); err == nil {
		t.Fatal("two types with one id")
	}
	bothModes(t, func(t *testing.T) {
		z := &tagZoo{Star: &tagDog{"rex", 3}, Animals: []tagAnimal{&tagCat{9}, nil, &tagDog{"a", 1}}, Any: tagVec{1, 2}}
		got, err := Marshal(z)
		if err != nil {
			t.Fatal(err)
		}
		want := "01 11111111 07726578 03000000 03000000 22222222 09000000 00000000 11111111 0361 01000000 33333333 0000803F 00000040"
		if !bytes.Equal(got, mustHex(t, want)) {
			t.Fatalf("\n got %X\nwant %s", got, want)
		}
		var back *tagZoo
		if err := UnmarshalExact(got, &back); err != nil {
			t.Fatal(err)
		}
		if !reflect.DeepEqual(back, z) {
			t.Fatalf("%+v", back)
		}
		// A registered type that is not an animal, in an animal slot: unknown.
		bad := mustHex(t, "01 33333333 0000803F 00000040 00000000 00000000")
		if err := Unmarshal(bad, &back); !errors.Is(err, ErrUnknownType) {
			t.Fatalf("struct in an animal slot: %v", err)
		}
		if err := Unmarshal(mustHex(t, "01 44444444"), &back); !errors.Is(err, ErrUnknownType) {
			t.Fatalf("unregistered id: %v", err)
		}
		if _, err := Marshal(&tagZoo{Star: &tagNotRegistered{}}); !errors.Is(err, ErrUnknownType) {
			t.Fatalf("writing an unregistered type: %v", err)
		}
		// A pointer to a type-id class takes its own id only.
		var dog *tagDog
		if err := Unmarshal(mustHex(t, "22222222 09000000"), &dog); !errors.Is(err, ErrUnknownType) {
			t.Fatalf("cat into a dog: %v", err)
		}
	})
}

// Layout raw structs: explicit offsets, Pack=1, Size.
type tagPacked struct {
	A uint8 `nino:"0"`
	B int64 `nino:"1"`
	C int16 `nino:"2"`
}

func (tagPacked) NinoLayout() string {
	return "format=Positional; header=None; trackReferences=false; raw=true; id=0xEF24AAA6; members=raw(11){A:byte@0:raw(1),B:long@1:raw(8),C:short@9:raw(2)}"
}

type tagSized struct {
	A int32
}

func (tagSized) NinoLayout() string { return "header=None; raw=true; members=raw(16){A:int@0:raw(4)}" }

type tagMixed struct {
	A uint8
	B int16
	C int32
	D uint8
}

// tagWide is `struct { byte A; Int128 B; int C; }`: Int128 aligned to 16 in the canonical layout (spec §5.2).
type tagWide struct {
	A uint8
	B Int128
	C int32
}

type tagTuple struct {
	Item1 uint8
	Item2 int64
}

func (tagTuple) NinoLayout() string { return "raw=false" }

// tagOffset is a System.DateTimeOffset, whose minutes come before its ticks in memory: its layout says so, as the
// layout of a struct holding it does, both in the order the fields are declared.
type tagOffset struct {
	Ticks   int64
	Minutes int32
}

const tagOffsetRaw = "raw(16){dateTime:System.DateTime@8:raw(8),offsetMinutes:int@0:raw(4)}"

func (tagOffset) NinoLayout() string { return "header=None; raw=true; members=" + tagOffsetRaw }

type tagHoldsOffset struct {
	A uint8
	B tagOffset
}

func (tagHoldsOffset) NinoLayout() string {
	return "header=None; raw=true; members=raw(24){A:byte@0:raw(1),B:System.DateTimeOffset@8:" + tagOffsetRaw + "}"
}

func TestTagRaw(t *testing.T) {
	bothModes(t, func(t *testing.T) {
		for _, c := range []struct {
			v    any
			want string
		}{
			{tagPacked{1, 2, 3}, "01 0200000000000000 0300"},
			{tagSized{5}, "05000000 000000000000000000000000"},
			{tagMixed{1, 2, 3, 4}, "01 00 0200 03000000 04 000000"},
			{tagTuple{1, 2}, "01 0200000000000000"},
			{tagHoldsOffset{1, tagOffset{2, 3}}, "01 00000000000000 03000000 00000000 0200000000000000"},
			{[]tagMixed{{1, 2, 3, 4}}, "01000000 01 00 0200 03000000 04 000000"},
			// The bytes .NET writes: B at 16, 48 bytes; Int128? and UInt128? elements at a stride of 16 + 16.
			{tagWide{1, Int128{Lo: ^uint64(1), Hi: ^uint64(0)}, 3},
				"01 000000000000000000000000000000 FEFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF 03000000 000000000000000000000000"},
			{[]NullableSlot[Int128]{NullableSlotOf(Int128{Lo: 5}), {}}, "02000000 01 000000000000000000000000000000 05000000000000000000000000000000" +
				" 00000000000000000000000000000000 00000000000000000000000000000000"},
			{[]NullableSlot[UInt128]{{}, NullableSlotOf(UInt128{Lo: 6})}, "02000000 00000000000000000000000000000000 00000000000000000000000000000000" +
				" 01 000000000000000000000000000000 06000000000000000000000000000000"},
		} {
			got, err := Marshal(c.v)
			if err != nil {
				t.Fatal(err)
			}
			if !bytes.Equal(got, mustHex(t, c.want)) {
				t.Fatalf("%T:\n got %X\nwant %s", c.v, got, c.want)
			}
			back := reflect.New(reflect.TypeOf(c.v))
			if err := UnmarshalExact(got, back.Interface()); err != nil || !reflect.DeepEqual(back.Elem().Interface(), c.v) {
				t.Fatalf("%T: %v %+v", c.v, err, back.Elem().Interface())
			}
		}
	})
}

// A repeated field (spec §5.2) is a [N]T: the elements of an [InlineArray(N)] struct, and a fixed-size buffer.
type (
	tagThree struct {
		Item [3]int32
	}
	// tagTwoMixed holds elements with padding, 12 bytes each.
	tagTwoMixed struct {
		Item [2]tagMixed
	}
	tagTwoMaybe struct {
		Item [2]NullableSlot[int32]
	}
	// tagRepeated: A at 0, B at 2, C at 8, D at 12 (12 bytes), E at 24 (24), F at 48 (16), G at 64, 72 bytes.
	tagRepeated struct {
		A uint8       `nino:"0"`
		B [3]int16    `nino:"1"`
		C [2]bool     `nino:"2"`
		D tagThree    `nino:"3"`
		E tagTwoMixed `nino:"4"`
		F tagTwoMaybe `nino:"5"`
		G int64       `nino:"6"`
	}
	tagRepeatedLaidOut tagRepeated
	// tagBufferLabel is not raw: its arrays lie between the members around them, without padding.
	tagBufferLabel struct {
		Id    uint8    `nino:"0"`
		Ints  [3]int16 `nino:"1"`
		Name  string   `nino:"2"`
		Flags [2]bool  `nino:"3"`
	}
	tagBufferLabelLaidOut tagBufferLabel
	tagBufferKeyed        struct {
		Ints [3]int16 `nino:"Ints"`
	}
)

const (
	tagThreeRaw    = "raw(12){Item:int@0:raw(4)*3}"
	tagTwoMixedRaw = "raw(24){Item:Test.Mixed@0:raw(12){A:byte@0:raw(1),B:short@2:raw(2),C:int@4:raw(4),D:byte@8:raw(1)}*2}"
	tagTwoMaybeRaw = "raw(16){Item:System.Nullable<int>@0:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}*2}"
)

func (tagRepeatedLaidOut) NinoLayout() string {
	return "header=None; raw=true; members=raw(72){A:byte@0:raw(1),B:short@2:raw(2)*3,C:bool@8:raw(1)*2,D:Test.Three@12:" + tagThreeRaw +
		",E:Test.TwoMixed@24:" + tagTwoMixedRaw + ",F:Test.TwoMaybe@48:" + tagTwoMaybeRaw + ",G:long@64:raw(8)}"
}

func (tagBufferLabelLaidOut) NinoLayout() string {
	return "header=None; raw=false; members=Id:byte:raw(1);Ints:short:raw(2)*3;Name:string:string;Flags:bool:raw(1)*2"
}

func (tagBufferKeyed) NinoLayout() string {
	return "format=Keyed; header=None; members=Ints:short:raw(2)*3:key=0x11111111"
}

func TestTagRepeated(t *testing.T) {
	const (
		repeated = "01 00 0200 0300 0400 01 01 0000 05000000 06000000 07000000" +
			" 01 00 0200 03000000 04 000000 05 00 0600 07000000 08 000000" +
			" 01 000000 09000000 00000000 00000000 0A00000000000000"
		label = "01 0200 0300 0400 0378 01 01"
	)
	three := [3]int16{2, 3, 4}
	bothModes(t, func(t *testing.T) {
		full := tagRepeated{A: 1, B: three, C: [2]bool{true, true}, D: tagThree{[3]int32{5, 6, 7}},
			E: tagTwoMixed{[2]tagMixed{{1, 2, 3, 4}, {5, 6, 7, 8}}},
			F: tagTwoMaybe{[2]NullableSlot[int32]{NullableSlotOf[int32](9), {}}}, G: 10}
		named := tagBufferLabel{Id: 1, Ints: three, Name: "x", Flags: [2]bool{true, true}}
		for _, c := range []struct {
			v    any
			want string
			bad  []int // where a byte of 2 is a bad bool or presence, in the last element of each array
		}{
			{full, repeated, []int{8, 9, 48, 56}},
			{tagRepeatedLaidOut(full), repeated, []int{8, 9, 48, 56}},
			{[]tagRepeatedLaidOut{{}, tagRepeatedLaidOut(full)}, "02000000" + strings.Repeat("00", 72) + repeated, []int{4 + 9, 76 + 9, 76 + 56}},
			{named, label, []int{9, 10}},
			{tagBufferLabelLaidOut(named), label, []int{9, 10}},
			{tagBufferKeyed{three}, "0E000000 11111111 06000000 0200 0300 0400", nil},
		} {
			want := mustHex(t, c.want)
			got, err := Marshal(c.v)
			if err != nil || !bytes.Equal(got, want) {
				t.Fatalf("%T: got %X, %v\nwant %X", c.v, got, err, want)
			}
			read := func(b []byte) (any, error) {
				back := reflect.New(reflect.TypeOf(c.v))
				err := UnmarshalExact(b, back.Interface())
				return back.Elem().Interface(), err
			}
			if back, err := read(got); err != nil || !reflect.DeepEqual(back, c.v) {
				t.Fatalf("%T read back: %v, %+v", c.v, err, back)
			}
			for _, at := range c.bad {
				b := bytes.Clone(got)
				b[at] = 2
				if _, err := read(b); !errors.Is(err, ErrInvalidData) {
					t.Fatalf("%T: a flag of 2 at %d: %v", c.v, at, err)
				}
			}
			for n := range got {
				if _, err := read(got[:n]); err == nil {
					t.Fatalf("%T: read from its first %d bytes", c.v, n)
				}
			}
		}
	})
}

// Tag validation: each error names the field.
type (
	badDupPos struct {
		A int32 `nino:"0"`
		B int32 `nino:"0"`
	}
	badGap struct {
		A int32 `nino:"0"`
		B int32 `nino:"2"`
	}
	badUntagged struct {
		A int32 `nino:"0"`
		B int32
	}
	badMixed struct {
		A int32 `nino:"0"`
		B int32 `nino:"B"`
	}
	badInt struct {
		Count int `nino:"0"`
	}
	badOmit struct {
		A int32 `nino:"A,omitempty"`
	}
	badOption struct {
		A int32 `nino:"0,wat"`
	}
	badUTF8 struct {
		A int32 `nino:"0,utf8"`
	}
	badFormer struct {
		A int32 `nino:"0,former=B"`
	}
	badUnexported struct {
		//lint:ignore U1000 an unexported field with a tag: the error under test
		a int32 `nino:"0"`
	}
	badKeyCollision struct {
		A int32 `nino:"A"`
		B int32 `nino:"B,former=A"`
	}
	badArray struct {
		A [4]string `nino:"0"`
	}
	badChan struct {
		C chan int `nino:"0"`
	}
	badLayoutCount struct {
		A int32 `nino:"0"`
	}
	badLayoutEnc struct {
		A int64  `nino:"0"`
		B string `nino:"1"`
	}
	badLayoutKey struct {
		A int32 `nino:"Nope"`
	}
	badTracked     struct{ A int32 }
	badClassValue  struct{ S tagSmall }
	badLayoutParse struct{ A int32 }
	badTolerantGap struct {
		A int32 `nino:"0"`
		C int32 `nino:"2"`
	}
	badEmbeddedPtr struct {
		*tagRaw
	}
	badElements struct{ A int32 }
	badPtrPtr   struct {
		P **int32 `nino:"0"`
	}
)

func (badSelfLayout) NinoLayout() string  { return "header=None; members=Items:X[]:seq(raw(4))" }
func (badLayoutCount) NinoLayout() string { return "members=A:int:raw(4);B:int:raw(4)" }
func (badLayoutEnc) NinoLayout() string   { return "members=A:int:raw(4);B:string:string" }
func (badLayoutKey) NinoLayout() string   { return "format=Keyed; members=A:int:raw(4):key=0x00000041" }
func (badTracked) NinoLayout() string     { return "trackReferences=true" }
func (badLayoutParse) NinoLayout() string { return "format=Sideways" }
func (badTolerantGap) NinoLayout() string {
	return "format=VersionTolerant; members=A:int:raw(4);B:int:raw(4);C:int:raw(4)"
}
func (badElements) NinoLayout() string { return "members=[elements]::seq(raw(4));A:int:raw(4)" }

// A T? field of a raw struct lies in its memory as the slot it is in a sequence (spec §6.2), with or without a
// layout: Id at 0, Total at 8 (16 bytes), Inner at 24 (a tagRaw?: 24 bytes), Count at 48, 56 bytes.
type tagRawOptional struct {
	Id    int32               `nino:"0"`
	Total *int64              `nino:"1"`
	Inner *tagRawStruct       `nino:"2"`
	Count NinoNullable[int32] `nino:"3"`
}

type tagRawOptionalLaidOut tagRawOptional

func (tagRawOptionalLaidOut) NinoLayout() string {
	return "header=None; raw=true; members=raw(56){Id:int@0:raw(4),Total:System.Nullable<long>@8:raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)}," +
		"Inner:System.Nullable<Test.Raw>@24:raw(24){hasValue:bool@0:raw(1),value:Test.Raw@8:raw(16){A:byte@0:raw(1),B:long@8:raw(8)}}," +
		"Count:Nino.Core.NinoNullable<int>@48:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}}"
}

func TestTagRawOptional(t *testing.T) {
	const present = "07000000 00000000 0100000000000000 0500000000000000" +
		" 0100000000000000 0100000000000000 0200000000000000 01000000 03000000"
	bothModes(t, func(t *testing.T) {
		five := int64(5)
		full := tagRawOptional{Id: 7, Total: &five, Inner: &tagRawStruct{1, 2}, Count: NinoNullableOf[int32](3)}
		for _, c := range []struct {
			v    tagRawOptional
			want string
		}{{full, present}, {tagRawOptional{Id: 7}, "07" + strings.Repeat("00", 55)}} {
			laidOut := tagRawOptionalLaidOut(c.v)
			for _, v := range []any{c.v, laidOut, []tagRawOptional{c.v}} {
				want := mustHex(t, c.want)
				if reflect.TypeOf(v).Kind() == reflect.Slice {
					want = append([]byte{1, 0, 0, 0}, want...)
				}
				got, err := Marshal(v)
				if err != nil || !bytes.Equal(got, want) {
					t.Fatalf("%T: got %X, %v\nwant %X", v, got, err, want)
				}
				// Read over a value that holds every field: an absent slot clears its field.
				back := reflect.New(reflect.TypeOf(v))
				if back.Elem().Kind() == reflect.Struct {
					back.Elem().Set(reflect.ValueOf(full).Convert(back.Elem().Type()))
				}
				if err := UnmarshalExact(got, back.Interface()); err != nil || !reflect.DeepEqual(back.Elem().Interface(), v) {
					t.Fatalf("%T read back: %v, %+v", v, err, back.Elem())
				}
			}
		}
		// Held through a pointer the type is a class, written member by member: each T? a presence byte and its value.
		const class = "01 07000000 01 0500000000000000 01 0100000000000000 0200000000000000 01000000 03000000"
		if got, err := Marshal(&full); err != nil || !bytes.Equal(got, mustHex(t, class)) {
			t.Fatalf("as a class: got %X, %v\nwant %s", got, err, class)
		}
		// A presence other than 0 or 1 is rejected (.NET: with NinoSettings.Untrusted), in Total, Inner and Count.
		for _, at := range []int{8, 24, 48} {
			bad := mustHex(t, present)
			bad[at] = 2
			var v tagRawOptional
			if err := Unmarshal(bad, &v); err == nil {
				t.Fatalf("a presence of 2 at %d was read", at)
			}
		}
	})
}

// .NET's NinoNullable<T> is a nino.NinoNullable[T]: its memory wherever it is (a presence and a value of a T each),
// where a *T is a T?, a presence byte and the value (Plain). The type says so by itself; a layout, when there is
// one, has to agree.
type tagNinoNullableFields struct {
	Tag   uint8               `nino:"0"`
	Count NinoNullable[int32] `nino:"1"`
}

type tagNinoNullables struct {
	One    NinoNullable[int32]           `nino:"0"`
	Wide   NinoNullable[Decimal]         `nino:"1"`
	Run    []NinoNullable[int32]         `nino:"2"`
	Map    map[int32]NinoNullable[int64] `nino:"3"`
	Fields tagNinoNullableFields         `nino:"4"`
	Plain  *int32                        `nino:"5"`
}

// The same types with the layouts a generator emits.
type tagNinoNullableFieldsLaidOut tagNinoNullableFields

func (tagNinoNullableFieldsLaidOut) NinoLayout() string {
	return "header=None; raw=true; members=raw(12){Tag:byte@0:raw(1),Count:Nino.Core.NinoNullable<int>@4:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}}"
}

type tagNinoNullablesLaidOut struct {
	One    NinoNullable[int32]           `nino:"0"`
	Wide   NinoNullable[Decimal]         `nino:"1"`
	Run    []NinoNullable[int32]         `nino:"2"`
	Map    map[int32]NinoNullable[int64] `nino:"3"`
	Fields tagNinoNullableFieldsLaidOut  `nino:"4"`
	Plain  *int32                        `nino:"5"`
}

func (tagNinoNullablesLaidOut) NinoLayout() string {
	return "format=Positional; header=Presence; members=" +
		"One:Nino.Core.NinoNullable<int>:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)};" +
		"Wide:Nino.Core.NinoNullable<decimal>:raw(32){hasValue:bool@0:raw(1),value:decimal@16:raw(16)};" +
		"Run:Nino.Core.NinoNullable<int>[]:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)});" +
		"Map:System.Collections.Generic.Dictionary<int, Nino.Core.NinoNullable<long>>:map(raw(4),raw(16){hasValue:bool@0:raw(1),value:long@8:raw(8)});" +
		"Fields:Test.Fields:raw(12){Tag:byte@0:raw(1),Count:Nino.Core.NinoNullable<int>@4:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}};" +
		"Plain:System.Nullable<int>:nullable(raw(4))"
}

func TestTagNinoNullable(t *testing.T) {
	const want = "01 0100000007000000 0000000000000000000000000000000000000000000000000000000000000000" +
		" 02000000 0100000005000000 0000000000000000 01000000 01000000 00000000000000000000000000000000" +
		" 02000000 0100000003000000 01 09000000"
	check := func(t *testing.T, v any, read func([]byte) (any, error)) {
		got, err := Marshal(v)
		if err != nil {
			t.Fatal(err)
		}
		if !bytes.Equal(got, mustHex(t, want)) {
			t.Fatalf("got %X\nwant %s", got, want)
		}
		if back, err := read(got); err != nil || !reflect.DeepEqual(back, v) {
			t.Fatalf("read back: %v, %+v", err, back)
		}
		// What .NET's untrusted mode rejects: a presence other than 0 or 1, a byte above its first, and a byte in a
		// value that is absent (One, One, Wide, the second of Run, Map's value, Fields.Count).
		for _, at := range []int{1, 2, 9 + 20, 45 + 8 + 4, 65 + 9, 77 + 5} {
			bad := bytes.Clone(got)
			bad[at] |= 2
			if _, err := read(bad); err == nil {
				t.Fatalf("a byte set at %d was read", at)
			}
		}
	}
	bothModes(t, func(t *testing.T) {
		seven, nine := NinoNullableOf[int32](7), int32(9)
		run := []NinoNullable[int32]{NinoNullableOf[int32](5), {}}
		absent := map[int32]NinoNullable[int64]{1: {}}
		// An absent value is zeros on the wire whatever Value holds.
		stale := []NinoNullable[int32]{NinoNullableOf[int32](5), {Value: 8}}
		if got, err := Marshal(stale); err != nil || !bytes.Equal(got, mustHex(t, "02000000 0100000005000000 0000000000000000")) {
			t.Fatalf("an absent element with a value: %X, %v", got, err)
		}
		t.Run("no layout", func(t *testing.T) {
			v := &tagNinoNullables{
				One: seven, Run: run, Map: absent,
				Fields: tagNinoNullableFields{Tag: 2, Count: NinoNullableOf[int32](3)}, Plain: &nine,
			}
			check(t, v, func(b []byte) (any, error) {
				var back *tagNinoNullables
				err := UnmarshalExact(b, &back)
				return back, err
			})
		})
		t.Run("layout", func(t *testing.T) {
			v := &tagNinoNullablesLaidOut{
				One: seven, Run: run, Map: absent,
				Fields: tagNinoNullableFieldsLaidOut{Tag: 2, Count: NinoNullableOf[int32](3)}, Plain: &nine,
			}
			check(t, v, func(b []byte) (any, error) {
				var back *tagNinoNullablesLaidOut
				err := UnmarshalExact(b, &back)
				return back, err
			})
		})
	})
	if v, ok := NinoNullableOf("x").Get(); v != "x" || !ok {
		t.Fatalf("Get of a value: %q, %v", v, ok)
	}
	if v, ok := (NinoNullable[int32]{Value: 4}).Get(); v != 0 || ok {
		t.Fatalf("Get of an absent value: %d, %v", v, ok)
	}
}

// A layout and the Go type have to name the same nullable: a run of a narrow NinoNullable<T> has the bytes of a T?
// run, so the sizes would let either through.
type (
	badNinoNullablePointer struct {
		Run []NullableSlot[int32] `nino:"0"`
	}
	badNullableSlotAlone struct {
		One NullableSlot[int32] `nino:"0"`
	}
	badNullableSlotText struct {
		Run []NullableSlot[string] `nino:"0"`
	}
	badPointerRun struct {
		Run []*int32 `nino:"0"`
	}
	badNullableValue struct {
		Run []NinoNullable[int32] `nino:"0"`
	}
	badNinoNullableText struct {
		S NinoNullable[string] `nino:"0"`
	}
)

func (badNinoNullablePointer) NinoLayout() string {
	return "members=Run:Nino.Core.NinoNullable<int>[]:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)})"
}

func (badPointerRun) NinoLayout() string {
	return "members=Run:System.Nullable<int>[]:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)})"
}

func (badNullableValue) NinoLayout() string {
	return "members=Run:System.Nullable<int>[]:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)})"
}

// A raw value has to lie as the layout around it says, not only to have its size: tagUnordered has no layout of its
// own, so its fields lie as Go declares them.
type (
	tagUnordered struct {
		Ticks   int64
		Minutes int32
	}
	badRawOrder struct {
		At tagUnordered `nino:"0"`
	}
	badRawOrderSlots struct {
		Run []NullableSlot[tagUnordered] `nino:"0"`
	}
	badRawOrderInRaw struct {
		A  int64        `nino:"0"`
		At tagUnordered `nino:"1"`
	}
	badRawCount struct {
		At tagUnordered `nino:"0"`
	}
	badSlotCount struct {
		Run []NullableSlot[int32] `nino:"0"`
	}
	badRawWithoutFields struct {
		A int32 `nino:"0"`
	}
)

func (badRawOrder) NinoLayout() string { return "members=At:System.DateTimeOffset:" + tagOffsetRaw }

func (badRawOrderSlots) NinoLayout() string {
	return "members=Run:System.Nullable<System.DateTimeOffset>[]:" +
		"seq(raw(24){hasValue:bool@0:raw(1),value:System.DateTimeOffset@8:" + tagOffsetRaw + "})"
}

func (badRawOrderInRaw) NinoLayout() string {
	return "header=None; raw=true; members=raw(24){A:long@0:raw(8),At:System.DateTimeOffset@8:" + tagOffsetRaw + "}"
}

func (badRawCount) NinoLayout() string { return "members=At:Ticks:raw(16){Ticks:long@0:raw(8)}" }
func (badSlotCount) NinoLayout() string {
	return "members=Run:System.Nullable<int>[]:seq(raw(8){value:int@4:raw(4)})"
}
func (badRawWithoutFields) NinoLayout() string { return "header=None; raw=true; members=raw(4)" }

// A C# union as nino-gen writes one: its cases' ids are its own, and a case's value keeps its header behind them, so
// it cannot be read as the polymorphic slot it looks like.
type (
	tagUnion interface {
		NinoUnionCase() string
		isTagUnion()
	}
	badUnion struct {
		U tagUnion `nino:"0"`
	}
)

// A [N]T is a repeated field of N values, no more: another count, another shape and a T that is not raw are refused.
type (
	badArrayEmpty struct {
		A [0]int32 `nino:"0"`
	}
	badArrayPointer struct {
		A [2]*int32 `nino:"0"`
	}
	badArrayOffset struct {
		A [2]DateTimeOffset `nino:"0"`
	}
	badSelfLayout struct {
		Items []badSelfLayout `nino:"0"`
	}
	badArraySelf struct {
		A [][2]badArraySelf `nino:"0"`
	}
	badArrayCount struct {
		A [4]int32 `nino:"0"`
	}
	badArrayWhole struct {
		A [3]int32 `nino:"0"`
	}
	badArrayItems struct {
		A [][3]int32 `nino:"0"`
	}
	badArrayScalar struct {
		A int32 `nino:"0"`
	}
	badArrayNullable struct {
		A [2]NullableSlot[int32] `nino:"0"`
	}
	badArrayInRaw struct {
		A [2]int16 `nino:"0"`
	}
	badRepeatZero struct {
		A [1]int32 `nino:"0"`
	}
	badRepeatText struct {
		A [1]string `nino:"0"`
	}
	badRepeatItems struct {
		A []int32 `nino:"0"`
	}
)

func (badArrayCount) NinoLayout() string  { return "members=A:int:raw(4)*3" }
func (badArrayWhole) NinoLayout() string  { return "members=A:Test.Three:" + tagThreeRaw }
func (badArrayItems) NinoLayout() string  { return "members=A:Test.Three[]:seq(" + tagThreeRaw + ")" }
func (badArrayScalar) NinoLayout() string { return "members=A:int:raw(4)*1" }
func (badArrayNullable) NinoLayout() string {
	return "members=A:Nino.Core.NinoNullable<int>:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}*2"
}
func (badArrayInRaw) NinoLayout() string {
	return "header=None; raw=true; members=raw(6){A:short@0:raw(2)*3}"
}
func (badRepeatZero) NinoLayout() string  { return "members=A:int:raw(4)*0" }
func (badRepeatText) NinoLayout() string  { return "members=A:string:string*1" }
func (badRepeatItems) NinoLayout() string { return "members=A:int[]:seq(raw(4)*3)" }

func TestTagErrors(t *testing.T) {
	for _, c := range []struct {
		v     any
		field string
		want  string
	}{
		{badDupPos{}, "B", "position 0 is also A's"},
		{badGap{}, "", "gap at 1"},
		{badUntagged{}, "B", "no position"},
		{badMixed{}, "", "mixed"},
		{badInt{}, "Count", "no fixed size"},
		{badOmit{}, "A", "omitempty"},
		{badOption{}, "A", "unknown option"},
		{badUTF8{}, "A", "utf8 applies"},
		{badFormer{}, "A", "keyed types only"},
		{badUnexported{}, "a", "unexported"},
		{badKeyCollision{}, "B", "is also A's"},
		{badArray{}, "A", "use a slice"},
		{badChan{}, "C", "no encoding"},
		{badLayoutCount{}, "", "1 fields for the 2 members"},
		{badLayoutEnc{}, "A", "layout member A is raw(4)"},
		{badLayoutKey{}, "A", `no member "Nope"`},
		{badTracked{}, "", "reference tracking"},
		{badClassValue{}, "S", "hold it through a pointer"},
		{badLayoutParse{}, "", "unknown format"},
		{badTolerantGap{}, "", "gap at 1"},
		{badEmbeddedPtr{}, "tagRaw", "embedded pointer"},
		{badElements{}, "", "collections"},
		{badPtrPtr{}, "P", "pointer to a ptr"},
		{badNinoNullablePointer{}, "Run", "is a nino.NinoNullable[T]"},
		{badNullableValue{}, "Run", "a T? a *T"},
		{badNullableSlotAlone{}, "One", "a single T? is a *T"},
		{badNullableSlotText{}, "Run", "a NullableSlot holds a raw value"},
		{badPointerRun{}, "Run", "nino.NullableSlot"},
		{badNinoNullableText{}, "S", "holds a raw value"},
		{badRawOrder{}, "At", "dateTime at 8, the Go type has it at 0"},
		{badRawOrderSlots{}, "Run", "value: dateTime at 8, the Go type has it at 0"},
		{badRawOrderInRaw{}, "At", "dateTime at 8, the Go type has it at 0"},
		{badRawCount{}, "At", "1 fields, the Go type has 2"},
		{badSlotCount{}, "Run", "1 fields, the Go type has a presence and a value"},
		{badRawWithoutFields{}, "", "1 fields for the 0 fields of the raw layout"},
		{badUnion{}, "U", "a C# union"},
		{badArrayEmpty{}, "A", "at least one value"},
		{badArrayPointer{}, "A", "nino.NullableSlot"},
		{badArrayOffset{}, "A", "use a slice"},
		{badSelfLayout{}, "Items", "does not write raw(4)"},
		{badArraySelf{}, "", "use a slice"},
		{badArrayCount{}, "A", "3 values, the Go type has 4"},
		{badArrayWhole{}, "A", "does not write raw(12)"},
		{badArrayItems{}, "A", "does not write raw(12)"},
		{badArrayScalar{}, "A", "does not write raw(4)*1"},
		{badArrayNullable{}, "A", "is a nino.NinoNullable[T]"},
		{badArrayInRaw{}, "A", "3 values, the Go type has 2"},
		{badRepeatZero{}, "", "bad count"},
		{badRepeatText{}, "", "without a fixed size"},
		{badRepeatItems{}, "", "unbalanced"},
	} {
		err := Check(reflect.TypeOf(c.v))
		var te *TagError
		if !errors.As(err, &te) {
			t.Errorf("%T: %v, want a TagError", c.v, err)
			continue
		}
		if te.Field != c.field || !strings.Contains(te.Detail, c.want) {
			t.Errorf("%T: %v (field %q), want field %q and %q", c.v, err, te.Field, c.field, c.want)
		}
		// The same error from Marshal and Unmarshal, before any byte.
		if _, merr := Marshal(c.v); merr == nil || merr.Error() != err.Error() {
			t.Errorf("%T: Marshal: %v", c.v, merr)
		}
	}
}

// A struct with unexported and skipped fields, embedded flattening, and untagged fields in order.
type tagBase struct {
	A int32
	B string
}

type tagDerived struct {
	tagBase
	C     int32
	cache int
	Skip  string `nino:"-"`
}

func TestTagEmbedded(t *testing.T) {
	got, err := Marshal(&tagDerived{tagBase: tagBase{1, "x"}, C: 2, cache: 5, Skip: "s"})
	if err != nil {
		t.Fatal(err)
	}
	if want := mustHex(t, "01 01000000 0378 02000000"); !bytes.Equal(got, want) {
		t.Fatalf("%X", got)
	}
}

// Plans built from many goroutines at once: one plan per type, the same bytes everywhere.
type tagConcurrent struct {
	A    int32                     `nino:"0"`
	Kids []tagConcurrent           `nino:"1"`
	Map  map[string]*tagConcurrent `nino:"2"`
}

func TestTagConcurrentPlans(t *testing.T) {
	v := &tagConcurrent{A: 1, Kids: []tagConcurrent{{A: 2}}, Map: map[string]*tagConcurrent{"x": {A: 3}}}
	want, err := Marshal(v)
	if err != nil {
		t.Fatal(err)
	}
	unsafeAccess.Store(false)
	defer unsafeAccess.Store(true)
	done := make(chan []byte)
	for i := 0; i < 8; i++ {
		go func() {
			b, _ := Marshal(v)
			var back *tagConcurrent
			if Unmarshal(b, &back) != nil {
				b = nil
			}
			done <- b
		}()
	}
	for i := 0; i < 8; i++ {
		if b := <-done; !bytes.Equal(b, want) {
			t.Fatalf("%X, want %X", b, want)
		}
	}
}

func TestParseHex32(t *testing.T) {
	for s, want := range map[string]int32{"0x0": 0, "0x7FFFFFFF": 0x7FFFFFFF, "0x80000000": -0x80000000,
		"0xffffffff": -1, "0xA": 10, "0X1f": 31} {
		if got, err := parseHex32(s); err != nil || got != want {
			t.Errorf("parseHex32(%q) = %d, %v; want %d", s, got, err, want)
		}
	}
	for _, s := range []string{"", "0x", "1F", "0x100000000", "0x1G", "0x-1", "0x+1", "0x 1"} {
		if _, err := parseHex32(s); err == nil {
			t.Errorf("parseHex32(%q) succeeded", s)
		}
	}
}

// Slices of strings, of a named string type too, read and written without a reflect.Value an element: the bytes of
// writeSlice, nil kept apart from empty, and a slice longer than its first capacity.
type tagWord string

type tagStrings struct {
	Plain []string  `nino:"0"`
	Named []tagWord `nino:"1"`
	Nil   []string  `nino:"2"`
	Empty []string  `nino:"3"`
	Mixed []string  `nino:"4"`
}

func TestTagStrings(t *testing.T) {
	bothModes(t, func(t *testing.T) {
		v := &tagStrings{Named: []tagWord{"a", "", "crème", "строка 🎉"}, Empty: []string{}}
		for i := range 300 {
			v.Plain = append(v.Plain, strings.Repeat("s", i%70))
			v.Mixed = append(v.Mixed, []string{"string", "crème brûlée", "字符串 🎉", "\xff"}[i%4])
		}
		got, err := Marshal(v)
		if err != nil {
			t.Fatal(err)
		}
		want, err := Serialize(v, func(w *Writer, v *tagStrings) {
			w.Present(true)
			writeSlice(w, v.Plain, (*Writer).String)
			writeSlice(w, v.Named, func(w *Writer, s tagWord) { w.String(string(s)) })
			writeSlice(w, v.Nil, (*Writer).String)
			writeSlice(w, v.Empty, (*Writer).String)
			writeSlice(w, v.Mixed, (*Writer).String)
		})
		if err != nil {
			t.Fatal(err)
		}
		if !bytes.Equal(got, want) {
			t.Fatalf("\n got %X\nwant %X", got, want)
		}
		var back *tagStrings
		if err := UnmarshalExact(got, &back); err != nil {
			t.Fatal(err)
		}
		for i := 3; i < len(v.Mixed); i += 4 {
			v.Mixed[i] = "\uFFFD" // not UTF-8: written as U+FFFD
		}
		if !reflect.DeepEqual(back, v) {
			t.Fatalf("read back\n%+v\nwant\n%+v", back, v)
		}
		if back.Nil != nil || back.Empty == nil {
			t.Fatal("nil and empty slices not kept apart")
		}
		for n := 0; n < len(got); n++ {
			if err := Unmarshal(got[:n], &back); err == nil {
				t.Fatalf("truncated to %d: no error", n)
			}
		}
	})
}

type tagMaps struct {
	IntString map[int32]string  `nino:"0"`
	LongLong  map[int64]int64   `nino:"1"`
	StrInt    map[string]int32  `nino:"2"`
	Named     map[tagWord]int32 `nino:"3"` // not a built-in type: through reflect
	Nil       map[int32]string  `nino:"4"`
	Empty     map[string]string `nino:"5"`
}

// TestTagMaps checks the maps of built-in types (read and written without reflect on the unsafe path) against
// generated code's calls, with keys in order, beside a map of a named type that takes reflect.
func TestTagMaps(t *testing.T) {
	bothModes(t, func(t *testing.T) {
		v := &tagMaps{IntString: map[int32]string{}, LongLong: map[int64]int64{}, StrInt: map[string]int32{},
			Named: map[tagWord]int32{}, Empty: map[string]string{}}
		for i := range 40 {
			v.IntString[int32(i*7919%101-50)] = strings.Repeat("crème ", i%5)
			v.LongLong[int64(i)<<40-int64(i)] = int64(-i)
			v.StrInt[strings.Repeat("k", i)] = int32(i)
			v.Named[tagWord(strings.Repeat("n", 40-i))] = int32(i)
		}
		got, err := Marshal(v)
		if err != nil {
			t.Fatal(err)
		}
		want, err := Serialize(v, func(w *Writer, v *tagMaps) {
			w.Present(true)
			writeSorted(w, v.IntString, (*Writer).I32, (*Writer).String)
			writeSorted(w, v.LongLong, (*Writer).I64, (*Writer).I64)
			writeSorted(w, v.StrInt, (*Writer).String, (*Writer).I32)
			writeSorted(w, v.Named, func(w *Writer, k tagWord) { w.String(string(k)) }, (*Writer).I32)
			w.NullLength()
			w.Length(0)
		})
		if err != nil {
			t.Fatal(err)
		}
		if !bytes.Equal(got, want) {
			t.Fatalf("\n got %X\nwant %X", got, want)
		}
		var back *tagMaps
		if err := UnmarshalExact(got, &back); err != nil {
			t.Fatal(err)
		}
		if !reflect.DeepEqual(back, v) || back.Nil != nil || back.Empty == nil {
			t.Fatalf("read back\n%+v\nwant\n%+v", back, v)
		}
		for n := 0; n < len(got); n++ {
			if err := Unmarshal(got[:n], &back); err == nil {
				t.Fatalf("truncated to %d: no error", n)
			}
		}
		// A key twice.
		twice, _ := Serialize(v, func(w *Writer, _ *tagMaps) {
			w.Present(true)
			w.Length(2)
			w.I32(1)
			w.String("a")
			w.I32(1)
			w.String("b")
		})
		var dup *tagMaps
		if err := Unmarshal(twice, &dup); !errors.Is(err, ErrDuplicateKey) {
			t.Fatalf("a key twice: %v", err)
		}
	})
}

func writeSorted[K cmp.Ordered, V any](w *Writer, m map[K]V, wk func(*Writer, K), wv func(*Writer, V)) {
	keys := make([]K, 0, len(m))
	for k := range m {
		keys = append(keys, k)
	}
	slices.Sort(keys)
	w.Length(len(keys))
	for _, k := range keys {
		wk(w, k)
		wv(w, m[k])
	}
}

type tagTimes []DateTime

type tagBlocks struct {
	Bools    []bool     `nino:"0"`
	Times    tagTimes   `nino:"1"`
	Days     []DateOnly `nino:"2"`
	Clocks   []TimeOnly `nino:"3"`
	Prices   []Decimal  `nino:"4"`
	Ids      []Guid     `nino:"5"`
	Signed   []Int128   `nino:"6"`
	Unsigned []UInt128  `nino:"7"`
	Empty    []bool     `nino:"8"`
}

// Slices of bools and BlockValues: the bytes writing each element gives, read back, nil and empty kept, and an
// invalid value rejected, on both paths (the unsafe one reads and writes them as blocks).
func TestTagBlocks(t *testing.T) {
	bothModes(t, func(t *testing.T) {
		v := &tagBlocks{
			Bools: []bool{true, false, true}, Times: tagTimes{NewDateTime(638712864000000000, KindUtc), 0},
			Days: []DateOnly{MaxDateOnly}, Clocks: []TimeOnly{MaxTimeOnly, 0}, Prices: []Decimal{{Flags: 3 << 16, Lo: 7}},
			Ids: []Guid{{1, 2}}, Signed: []Int128{{Lo: 1, Hi: 2}}, Empty: []bool{},
		}
		got, err := Marshal(v)
		if err != nil {
			t.Fatal(err)
		}
		want, err := Serialize(v, func(w *Writer, v *tagBlocks) {
			w.Present(true)
			writeSlice(w, v.Bools, (*Writer).Bool)
			writeSlice(w, v.Times, (*Writer).DateTime)
			writeSlice(w, v.Days, (*Writer).DateOnly)
			writeSlice(w, v.Clocks, (*Writer).TimeOnly)
			writeSlice(w, v.Prices, (*Writer).Decimal)
			writeSlice(w, v.Ids, (*Writer).Guid)
			writeSlice(w, v.Signed, (*Writer).I128)
			writeSlice(w, v.Unsigned, (*Writer).U128)
			writeSlice(w, v.Empty, (*Writer).Bool)
		})
		if err != nil || !bytes.Equal(got, want) {
			t.Fatalf("\n got %X\nwant %X (%v)", got, want, err)
		}
		var back *tagBlocks
		if err := UnmarshalExact(got, &back); err != nil || !reflect.DeepEqual(back, v) {
			t.Fatalf("read back %+v (%v)", back, err)
		}
		// The first DateTime's kind bits kept, its ticks past MaxTicks.
		bad := append([]byte(nil), got...)
		at := 1 + 4 + 3 + 4
		binary.LittleEndian.PutUint64(bad[at:], uint64(MaxTicks+1))
		if err := UnmarshalExact(bad, &back); !errors.Is(err, ErrInvalidData) {
			t.Fatalf("a DateTime past MaxTicks: %v", err)
		}
		bad = append([]byte(nil), got...)
		bad[1+4+1] = 2
		if err := UnmarshalExact(bad, &back); !errors.Is(err, ErrInvalidData) {
			t.Fatalf("a bool of 2: %v", err)
		}
	})
}

// A set of T? of a raw T (HashSet<T?>) is a map keyed by nino.NullableSlot[T]: the slots of a T?[], written null
// first and then in the values' order, and an element read twice (null, or a value) is rejected, with or without a
// layout.
type tagSlotSet struct {
	Ints  map[NullableSlot[int32]]struct{}   `nino:"0"`
	Wide  map[NullableSlot[Int128]]struct{}  `nino:"1"`
	Reals map[NullableSlot[float64]]struct{} `nino:"2"`
}

type tagSlotSetLaidOut struct {
	Ints map[NullableSlot[int32]]struct{} `nino:"0"`
}

func (tagSlotSetLaidOut) NinoLayout() string {
	return "header=None; members=Ints:System.Collections.Generic.HashSet<System.Nullable<int>>:seq(raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)})"
}

func TestTagSlotSets(t *testing.T) {
	const ints = "03000000 0000000000000000 01000000FEFFFFFF 0100000007000000"
	bothModes(t, func(t *testing.T) {
		v := tagSlotSet{
			Ints:  map[NullableSlot[int32]]struct{}{NullableSlotOf[int32](7): {}, {}: {}, NullableSlotOf[int32](-2): {}},
			Wide:  map[NullableSlot[Int128]]struct{}{NullableSlotOf(Int128{Lo: 5}): {}},
			Reals: map[NullableSlot[float64]]struct{}{},
		}
		want := mustHex(t, ints+"01000000 01"+strings.Repeat("00", 15)+"05"+strings.Repeat("00", 15)+"00000000")
		got, err := Marshal(v)
		if err != nil || !bytes.Equal(got, want) {
			t.Fatalf("got %X, %v\nwant %X", got, err, want)
		}
		var back tagSlotSet
		if err := UnmarshalExact(got, &back); err != nil || !reflect.DeepEqual(back, v) {
			t.Fatalf("read back: %v, %+v", err, back)
		}
		laidOut := tagSlotSetLaidOut{Ints: v.Ints}
		if got, err := Marshal(laidOut); err != nil || !bytes.Equal(got, mustHex(t, ints)) {
			t.Fatalf("with a layout: got %X, %v", got, err)
		}
		// Null twice, a value twice, two NaNs.
		for name, bad := range map[string]string{
			"null twice":    "02000000 0000000000000000 0000000000000000" + "00000000 00000000",
			"a value twice": "02000000 0100000007000000 0100000007000000" + "00000000 00000000",
			"a NaN twice":   "00000000 00000000 02000000 0100000000000000 000000000000F87F 0100000000000000 010000000000F07F",
		} {
			var e *Error
			if err := Unmarshal(mustHex(t, bad), &back); !errors.As(err, &e) || e.Code != CodeDuplicateKey {
				t.Fatalf("%s: %v", name, err)
			}
		}
		// A null whose value bytes are not zero is not canonical (spec §9.3), before any duplicate is looked for.
		if err := Unmarshal(mustHex(t, "02000000 0000000000000000 0000000007000000"+"00000000 00000000"), &back); err == nil {
			t.Fatal("null with a value: no error")
		}
		var one tagSlotSetLaidOut
		if err := Unmarshal(mustHex(t, "02000000 0000000000000000 0000000000000000"), &one); err == nil {
			t.Fatal("null twice with a layout was read")
		}
	})
}
