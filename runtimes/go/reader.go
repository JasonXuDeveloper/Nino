package nino

import (
	"encoding/binary"
	"math"
	"strconv"
)

// Reader reads values from bytes written by Nino. Every read is bounds checked, and every length is checked
// against the bytes left before anything is allocated.
//
// Errors are sticky: the first failure is recorded (see [Reader.Err]), the unread data is dropped, and every later
// read returns a zero value without reading. Generated code reads a whole value and checks Err once at the end
// (or once per element in a loop); the top-level [Deserialize] returns no value when Err is set. Nothing in the
// reader panics on any input.
//
// A Reader holds no reference to anything but the data, its own queues and the blocks strings are read into:
// reuse one with [Reader.Reset] to read without allocating it again.
type Reader struct {
	// The unread bytes up to the current end: the end of the data, of the region being read, or of a deferred
	// body. Always a reslice of data, so its capacity gives the position (see pos).
	buf []byte
	// The whole data, for positions and for the sections of deferred bodies.
	data []byte
	err  *Error
	// Open class bodies (see InlineDepth), struct bodies counted by EnterStruct, and open regions.
	depth   int32
	structs int32
	regions int32
	// Deferred bodies and tracked objects, created on first use.
	ctx *readContext
	// The block short strings are converted into and where its room starts (see textRoom), kept across Reset. The
	// room is an offset, not a reslice of text: a string read stores an int, not a pointer (a write barrier while
	// the GC marks).
	text   []byte
	textAt int
	// The block of strings StringPtr and UTF8Ptr point into and the next one free (see [Reader.stringBox]), kept
	// across Reset; an offset, as textAt is.
	boxes []string
	boxAt int
	// The slots that check a set's elements or a dictionary's keys for a repeat (unique.go), kept across Reset.
	keys []uint64
	// The memory collections may still allocate ahead of their elements in this read (see [Reader.SliceCap]).
	budget uint64
}

// NewReader returns a reader of data.
func NewReader(data []byte) *Reader {
	r := &Reader{}
	r.Reset(data)
	return r
}

// Reset starts reading data from its start, keeping the queues allocated by earlier reads.
func (r *Reader) Reset(data []byte) {
	r.start(data)
	r.err = nil
	r.depth = 0
	r.structs = 0
	r.regions = 0
	if r.ctx != nil {
		r.ctx.reset()
	}
}

// start points a reader that holds nothing of an earlier read at data.
func (r *Reader) start(data []byte) {
	// The capacity is cut to the length: positions count from the start of data to the end of its capacity.
	data = data[:len(data):len(data)]
	r.buf = data
	r.data = data
	r.budget = uint64(len(data))*amplification + presizeFloor
}

// Err returns the first failure, or nil.
func (r *Reader) Err() error {
	if r.err == nil {
		return nil
	}
	return r.failure()
}

// Failed reports whether a read failed. Loops in generated code stop on it.
func (r *Reader) Failed() bool { return r.err != nil }

// Pos returns the number of bytes consumed from the start of the data.
func (r *Reader) Pos() int { return cap(r.data) - cap(r.buf) }

// Remaining returns the number of bytes left (in the region being read, inside one).
func (r *Reader) Remaining() int { return len(r.buf) }

// More reports whether bytes are left: the end-of-region check of version-tolerant members and keyed members.
func (r *Reader) More() bool { return len(r.buf) != 0 }

// Fail records an error of code at the current position, unless one is recorded already, and drops the unread
// data. For generated and custom code that finds invalid data.
//
//go:noinline
func (r *Reader) Fail(code Code, detail string) {
	if r.err == nil {
		r.err = &Error{Code: code, Offset: r.Pos(), Detail: detail}
	}
	r.buf = r.buf[:0]
}

// The failures of the reads that Go inlines, for stop: each is complete but for its offset (and errFlag's byte), which
// failure adds.
var (
	errEnd   = &Error{Code: CodeEndOfData}
	errFlag  = &Error{Code: CodeInvalidData, Detail: "invalid bool or presence byte "}
	errTwice = &Error{Code: CodeDuplicateKey, Detail: "keyed member repeated"}
	errDeep  = &Error{Code: CodeTooDeep, Detail: strconv.Itoa(MaxDepth) + " open bodies"}
)

// stop is Fail without a call, which alone would take 57 of the 80 nodes that Go inlines: the reads of a few bytes
// fail with it, so that generated code holds them. A failed reader stays where it is, so Err can add the offset.
func (r *Reader) stop(why *Error) {
	if r.err == nil {
		r.err = why
	}
	r.buf = r.buf[:0]
}

// failure returns the error, and completes it first when stop recorded it.
//
//go:noinline
func (r *Reader) failure() *Error {
	switch r.err {
	case errEnd, errTwice, errDeep:
		r.err = &Error{Code: r.err.Code, Offset: r.Pos(), Detail: r.err.Detail}
	case errFlag:
		at := r.Pos()
		r.err = &Error{Code: r.err.Code, Offset: at, Detail: r.err.Detail + strconv.Itoa(int(r.data[at]))}
	}
	return r.err
}

//go:noinline
func (r *Reader) eof() { r.Fail(CodeEndOfData, "") }

//go:noinline
func (r *Reader) badLength(n int64) { r.Fail(CodeInvalidLength, strconv.FormatInt(n, 10)) }

// Take consumes n bytes and returns them (a slice of the data, valid as long as the data is), or fails and returns
// nil. A run of fixed-size values is read with one Take and decoded at constant offsets: generated code checks the
// length first (`b := r.Take(12); if len(b) < 12 { return }`), which also lets the compiler drop the bounds checks.
func (r *Reader) Take(n int) []byte {
	b := r.buf
	if uint(n) > uint(len(b)) {
		r.stop(errEnd)
		return nil
	}
	r.buf = b[n:]
	return b[:n:n]
}

// Skip consumes n bytes.
func (r *Reader) Skip(n int) {
	if uint(n) > uint(len(r.buf)) {
		r.stop(errEnd)
		return
	}
	r.buf = r.buf[n:]
}

// Bool reads a bool. A byte other than 0 or 1 fails with CodeInvalidData, as in every runtime (specification §9.3).
func (r *Reader) Bool() bool { return r.flag() }

// flag reads a byte that must be 0 or 1.
func (r *Reader) flag() bool {
	b := r.buf
	if len(b) < 1 {
		r.stop(errEnd)
		return false
	}
	if b[0] > 1 {
		r.stop(errFlag)
		return false
	}
	r.buf = b[1:]
	return b[0] == 1
}

// BoolAt decodes a bool byte taken from a raw block (a raw struct's field): it fails for anything but 0 or 1, as
// [Reader.Bool] does (.NET copies such bytes as they are unless NinoSettings.Untrusted is set, specification §9.11).
func (r *Reader) BoolAt(b byte) bool {
	if b > 1 {
		r.badBool(b)
		return false
	}
	return b == 1
}

//go:noinline
func (r *Reader) badBool(b byte) { r.Fail(CodeInvalidData, "invalid bool "+strconv.Itoa(int(b))) }

// NinoNullableAt checks the presence and value of a .NET NinoNullable<T> or a raw T? slot.
// The presence starts with 0 or 1 and its remaining bytes must be zero. The value must be all zero when absent.
func (r *Reader) NinoNullableAt(presence, value []byte) bool {
	if len(presence) == 0 {
		return false
	}
	present := r.BoolAt(presence[0])
	var set byte
	for _, b := range presence[1:] {
		set |= b
	}
	if !present {
		for _, b := range value {
			set |= b
		}
	}
	if set != 0 {
		r.Fail(CodeInvalidData, "invalid nullable slot padding or absent value")
		return false
	}
	return present
}

// U8 reads a byte.
func (r *Reader) U8() uint8 {
	b := r.buf
	if len(b) < 1 {
		r.stop(errEnd)
		return 0
	}
	r.buf = b[1:]
	return b[0]
}

// I8 reads an sbyte.
func (r *Reader) I8() int8 { return int8(r.U8()) }

// U16 reads a ushort.
func (r *Reader) U16() uint16 {
	b := r.buf
	if len(b) < 2 {
		r.stop(errEnd)
		return 0
	}
	r.buf = b[2:]
	return binary.LittleEndian.Uint16(b)
}

// I16 reads a short.
func (r *Reader) I16() int16 { return int16(r.U16()) }

// Char reads a char: one UTF-16 code unit.
func (r *Reader) Char() uint16 { return r.U16() }

// U32 reads a uint.
func (r *Reader) U32() uint32 {
	b := r.buf
	if len(b) < 4 {
		r.stop(errEnd)
		return 0
	}
	r.buf = b[4:]
	return binary.LittleEndian.Uint32(b)
}

// I32 reads an int.
func (r *Reader) I32() int32 { return int32(r.U32()) }

// U64 reads a ulong (also UIntPtr, always 8 bytes).
func (r *Reader) U64() uint64 {
	b := r.buf
	if len(b) < 8 {
		r.stop(errEnd)
		return 0
	}
	r.buf = b[8:]
	return binary.LittleEndian.Uint64(b)
}

// I64 reads a long (also IntPtr, always 8 bytes).
func (r *Reader) I64() int64 { return int64(r.U64()) }

// F32 reads a float, its bits kept (NaN payloads included).
func (r *Reader) F32() float32 { return math.Float32frombits(r.U32()) }

// F64 reads a double, its bits kept (NaN payloads included).
func (r *Reader) F64() float64 { return math.Float64frombits(r.U64()) }

// Present reads the presence byte of a nullable value, a Tuple or a sealed class: true when the value follows. A
// byte other than 0 or 1 fails with CodeInvalidData, as in every runtime (specification §9.3).
func (r *Reader) Present() bool { return r.flag() }

// TypeID reads the type id in front of a polymorphic value (0 for null).
func (r *Reader) TypeID() int32 { return r.I32() }

// Length reads a collection length: -1 for null, else a count n for which n * minSize bytes are left (minSize is
// the fewest bytes an element takes on the wire, at least 1 unless the elements may take none). Any other value
// fails with CodeInvalidLength and returns -1, so a failed read reads as null.
func (r *Reader) Length(minSize int) int {
	n := r.I32()
	if n < 0 || r.err != nil {
		if n < NullLength {
			r.badLength(int64(n))
		}
		return -1
	}
	if uint64(n)*uint64(max(minSize, 0)) > uint64(len(r.buf)) {
		r.badLength(int64(n))
		return -1
	}
	return int(n)
}

// ByteArray reads a byte[]: length, then the bytes (a copy). nil for null.
func (r *Reader) ByteArray() []byte {
	n := r.Length(1)
	if n < 0 {
		return nil
	}
	b := r.Take(n)
	if len(b) != n {
		return nil
	}
	out := make([]byte, n)
	copy(out, b)
	return out
}

// ByteArrayView reads a byte[] without copying it: a slice of the data (nil for null), valid as long as the data is.
func (r *Reader) ByteArrayView() []byte {
	n := r.Length(1)
	if n < 0 {
		return nil
	}
	return r.Take(n)
}

// SliceCap returns the capacity to give a slice of n elements of elemSize bytes in memory before reading them: n,
// while the slices and maps the read has allocated ahead of their elements take at most 16 bytes of memory per byte
// of data (plus 16 KB), and then what is left of that budget (at least one element). Data claiming more elements
// than it holds then fails after allocating a bounded multiple of its size, however deep its collections nest (a
// budget per collection let each nested one claim the bytes left again: 120 nested lists in 1 MB allocated 959 MB).
func (r *Reader) SliceCap(n, elemSize int) int {
	if n <= 0 {
		return 0
	}
	return r.capacity(n, elemSize)
}

// capacity is [Reader.SliceCap] of n > 0 slots of slotSize bytes (a map's adds its table's own, hashSlot): n while
// the budget holds them, else what it holds plus one (fewer than n), spending it.
func (r *Reader) capacity(n, slotSize int) int {
	slot := uint64(slotSize)
	size := uint64(n) * slot
	if size > r.budget {
		// slot > 0 here: a slot of 0 bytes (an empty struct) never exceeds the budget.
		n = int(r.budget/slot) + 1
		size = r.budget
	}
	r.budget -= size
	return n
}
