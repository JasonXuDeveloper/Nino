package corpustest

import (
	"bytes"
	"errors"
	"strconv"
	"testing"

	nino "github.com/JasonXuDeveloper/Nino/runtimes/go/v4"
)

// Nested is how a class is written whose one member with a value is a collection that holds itself.
type Nested struct {
	Before, After []byte // The class's bytes around the collection.
	Keyed         bool   // Whether an element stands behind its index as a string key, as a map's does.
	Close         []byte // The bytes after each element.
}

var null = []byte{0xFF, 0xFF, 0xFF, 0xFF}

// NestedTree and NestedDictTree are the corpus's TreeHolder with its list or its map, the other one null.
var (
	NestedTree     = Nested{Before: []byte{1}, After: null}
	NestedDictTree = Nested{Before: append([]byte{1}, null...), Keyed: true}
)

// data returns the class with an element in its collection for each of items: so many collections of one element, each
// inside the one before, around leaf.
func (n Nested) data(leaf []byte, items ...int) []byte {
	w := nino.NewWriter(0)
	key := func(i int) {
		if n.Keyed {
			w.String(strconv.Itoa(i))
		}
	}
	w.Raw(n.Before)
	w.I32(int32(len(items)))
	for i, levels := range items {
		key(i)
		for range levels {
			w.I32(1)
			key(0)
		}
		w.Raw(leaf)
		for range levels + 1 {
			w.Raw(n.Close)
		}
	}
	w.Raw(n.After)
	return w.Bytes()
}

// SelfNesting checks where the nesting of a collection that holds itself ends, as in .NET: the class's body is one of
// the 512 levels, the outermost collection none, and an element inside it one more than what holds it, an empty or null
// one too. It reads and writes the last level that fits and refuses the next, alone and behind an element that is one
// level short of it (a count that is off after an element moves the limit of the one behind it). wrap puts a value's
// collection into a new one, as its only element.
func SelfNesting[T any](t *testing.T, n Nested, read func(*nino.Reader) T, write func(*nino.Writer, T), wrap func(T)) {
	t.Helper()
	for _, leaf := range [][]byte{{0, 0, 0, 0}, null} {
		for _, c := range []struct{ fits, tooDeep []int }{{[]int{510}, []int{511}}, {[]int{509, 510}, []int{510, 511}}} {
			data := n.data(leaf, c.fits...)
			v, err := nino.DeserializeExact(data, read)
			if err != nil {
				t.Fatalf("reading %d levels around %x: %v", c.fits, leaf, err)
			}
			if got, err := nino.Append(Dirty(), v, write); err != nil || !bytes.Equal(got, data) {
				t.Fatalf("writing %d levels around %x: %v", c.fits, leaf, err)
			}
			wrap(v)
			if _, err := nino.Serialize(v, write); !errors.Is(err, nino.ErrTooDeep) {
				t.Fatalf("writing %d levels around %x: %v", c.tooDeep, leaf, err)
			}
			if _, err := nino.DeserializeExact(n.data(leaf, c.tooDeep...), read); !errors.Is(err, nino.ErrTooDeep) {
				t.Fatalf("reading %d levels around %x: %v", c.tooDeep, leaf, err)
			}
		}
	}
}
