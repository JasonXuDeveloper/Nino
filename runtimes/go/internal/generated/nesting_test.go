package generated

import (
	"bytes"
	"encoding/binary"
	"errors"
	"runtime"
	"testing"

	nino "github.com/JasonXuDeveloper/Nino/runtimes/go/v4"
	"github.com/JasonXuDeveloper/Nino/runtimes/go/v4/internal/corpustest"
)

// Nested lists that each claim as many elements as bytes are left, then fail at the end of the data: what the read
// allocates ahead of the elements is bounded for the whole read (Reader.SliceCap), not per list, so 120 such lists
// in 1 MB allocate a few times 16 MB, not 120 times (959 MB with a budget per list).
func TestNestedClaimsShareTheBudget(t *testing.T) {
	const n = 1 << 20
	data := make([]byte, n)
	at := 0
	for k := 0; k < 120; k++ {
		data[at] = 1 // presence; Value 0
		at += 5
		binary.LittleEndian.PutUint32(data[at:], uint32(n-at-4))
		at += 4
	}
	runtime.GC()
	var before, after runtime.MemStats
	runtime.ReadMemStats(&before)
	r := nino.NewReader(data)
	ReadTreeNode(r)
	runtime.ReadMemStats(&after)
	if r.Err() == nil {
		t.Fatal("read past the data")
	}
	if mb := (after.TotalAlloc - before.TotalAlloc) >> 20; mb > 64 {
		t.Fatalf("allocated %d MB for 1 MB of data", mb)
	}
}

// A class whose members nest nothing is not counted among the open bodies, but it is deferred at the same depth as any
// other: below 127 open bodies it is read and written in place, below 128 after them.
func TestUncountedBodiesDefer(t *testing.T) {
	const value, marker = 0x04030201, 0x5A
	leaf := &TolerantLeaf{A: value, B: value}
	body := []byte{8, 0, 0, 0, 1, 2, 3, 4, 1, 2, 3, 4}
	for _, open := range []int32{0, 1, nino.InlineDepth - 1, nino.InlineDepth} {
		w := nino.NewWriter(0)
		for range open {
			w.EnterBody()
		}
		WriteTolerantLeaf(w, leaf)
		WriteTolerantLeaf(w, leaf)
		w.U8(marker)
		if open > 0 {
			w.ExitBody(0)
		}
		want := bytes.Join([][]byte{{1}, body, {1}, body, {marker}}, nil)
		if open == nino.InlineDepth {
			want = bytes.Join([][]byte{{1, 1, marker}, body, body}, nil)
		}
		if !bytes.Equal(w.Bytes(), want) || w.Err() != nil {
			t.Fatalf("%d open: %v\n got %x\nwant %x", open, w.Err(), w.Bytes(), want)
		}
		r := nino.NewReader(want)
		for range open {
			r.EnterBody()
		}
		first := ReadTolerantLeaf(r)
		second := new(TolerantLeaf)
		ReadTolerantLeafInto(r, &second)
		if r.U8() != marker {
			t.Fatalf("%d open: no marker after the bodies: %v", open, r.Err())
		}
		if open > 0 {
			r.ExitBody(0)
		}
		if r.Err() != nil || r.More() || *first != *leaf || *second != *leaf {
			t.Fatalf("%d open: %v %v %v", open, r.Err(), first, second)
		}
	}
}

func TestSelfNestingLimit(t *testing.T) {
	corpustest.SelfNesting(t, corpustest.NestedTree, ReadTreeHolder, WriteTreeHolder,
		func(v *TreeHolder) { v.Tree = []Tree{v.Tree} })
	corpustest.SelfNesting(t, corpustest.NestedDictTree, ReadTreeHolder, WriteTreeHolder,
		func(v *TreeHolder) { v.DictTree = []nino.Entry[string, DictTree]{{Value: v.DictTree}} })
}

// The loops of a writer go on after it has failed, so the first level refused has to stop every later one: a list held
// twice at each level, or one that holds itself twice, has 2^511 ways down to the limit.
func TestSharedListsStopAtTheLimit(t *testing.T) {
	// Shared at 20 levels only: enough to see, and it ends either way.
	shared := Tree{}
	for i := range 512 {
		if i < 20 {
			shared = Tree{shared, shared}
		} else {
			shared = Tree{shared}
		}
	}
	self := make(Tree, 2)
	self[0], self[1] = self, self
	for name, tree := range map[string]Tree{"shared": shared, "self": self} {
		w := nino.NewWriter(0)
		WriteTreeHolder(w, &TreeHolder{Tree: tree})
		// Two lengths a level at most: the first list's, and that of the second, which is refused at once.
		if !errors.Is(w.Err(), nino.ErrTooDeep) || w.Len() > 1+2*4*512 {
			t.Fatalf("%s: %v after %d bytes", name, w.Err(), w.Len())
		}
	}
}
