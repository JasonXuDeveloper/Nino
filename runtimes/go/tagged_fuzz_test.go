package nino

import (
	"bytes"
	"errors"
	"reflect"
	"testing"
)

// fuzzTargets are the tag-mapped types FuzzTagged reads into: every kind of codec, keyed and tolerant bodies,
// polymorphic slots, self-nesting structs and deep class chains.
var fuzzTargets = []reflect.Type{
	reflect.TypeFor[*tagAll](),
	reflect.TypeFor[*tagKeyed](),
	reflect.TypeFor[*tagTolLeaf](),
	reflect.TypeFor[*tagZoo](),
	reflect.TypeFor[*tagChain](),
	reflect.TypeFor[tagTree](),
	reflect.TypeFor[*tagRecordChain](),
	reflect.TypeFor[[]tagPacked](),
	reflect.TypeFor[map[string][]*tagKeyed](),
	reflect.TypeFor[*tagNinoNullables](),
	reflect.TypeFor[tagSlotSetLaidOut](),
	reflect.TypeFor[[]tagRepeatedLaidOut](),
	reflect.TypeFor[*tagBufferLabel](),
}

// FuzzTagged reads arbitrary bytes into tag-mapped types (the first byte picks one). Reading must never panic, must
// fail with an *Error, and must leave the target unchanged on failure; a value read successfully must write and
// read back to the same bytes.
func FuzzTagged(f *testing.F) {
	if err := Register((*tagDog)(nil), (*tagCat)(nil), tagVec{}); err != nil {
		f.Fatal(err)
	}
	seed := func(i byte, v any) {
		b, err := Marshal(v)
		if err != nil {
			f.Fatal(err)
		}
		f.Add(append([]byte{i}, b...))
	}
	seed(0, sampleAll())
	seed(1, &tagKeyed{ID: 1, Name: str("n"), Score: 2})
	seed(2, &tagTolLeaf{A: 1, B: 2})
	seed(3, &tagZoo{Star: &tagDog{"rex", 3}, Animals: []tagAnimal{&tagCat{9}, nil}, Any: tagVec{1, 2}})
	var chain *tagChain
	for i := 0; i < 140; i++ {
		chain = &tagChain{Value: int32(i), Next: chain}
	}
	seed(4, chain)
	seed(5, tagTree{Kids: []tagTree{{}, {Kids: []tagTree{{}}}}})
	seed(6, &tagRecordChain{Value: 1, Next: &tagRecordChain{Value: 2}})
	seed(7, []tagPacked{{1, 2, 3}})
	seed(8, map[string][]*tagKeyed{"a": {{ID: 1}, nil}})
	seed(9, &tagNinoNullables{
		One: NinoNullableOf[int32](7), Run: []NinoNullable[int32]{NinoNullableOf[int32](5), {}},
		Map: map[int32]NinoNullable[int64]{1: {}}, Fields: tagNinoNullableFields{Tag: 2, Count: NinoNullableOf[int32](3)},
	})
	// Sets of T?: distinct (a null beside a zero), then null twice and a value twice, which are rejected.
	seed(10, tagSlotSetLaidOut{
		Ints: map[NullableSlot[int32]]struct{}{{}: {}, NullableSlotOf[int32](0): {}, NullableSlotOf[int32](7): {}},
	})
	f.Add(append([]byte{10}, hx("02000000 0000000000000000 0000000007000000")...))
	f.Add(append([]byte{10}, hx("02000000 0100000007000000 0100000007000000")...))
	seed(11, []tagRepeatedLaidOut{{}, {C: [2]bool{false, true}, F: tagTwoMaybe{[2]NullableSlot[int32]{{}, NullableSlotOf[int32](1)}}}})
	seed(12, &tagBufferLabel{Ints: [3]int16{1, 2, 3}, Name: "n", Flags: [2]bool{true, false}})
	f.Fuzz(func(t *testing.T, data []byte) {
		if len(data) == 0 {
			return
		}
		typ := fuzzTargets[int(data[0])%len(fuzzTargets)]
		data = data[1:]
		target := reflect.New(typ)
		err := Unmarshal(data, target.Interface())
		if err != nil {
			var e *Error
			if !errors.As(err, &e) {
				t.Fatalf("error of type %T: %v", err, err)
			}
			if !target.Elem().IsZero() {
				t.Fatal("a failed Unmarshal changed its target")
			}
			return
		}
		once, err := Marshal(target.Elem().Interface())
		if err != nil {
			t.Fatalf("a value read did not write back: %v", err)
		}
		again := reflect.New(typ)
		if err := UnmarshalExact(once, again.Interface()); err != nil {
			t.Fatalf("written bytes %x did not read back: %v", once, err)
		}
		twice, err := Marshal(again.Elem().Interface())
		if err != nil || !bytes.Equal(once, twice) {
			t.Fatalf("not stable: %x then %x (%v)", once, twice, err)
		}
	})
}
