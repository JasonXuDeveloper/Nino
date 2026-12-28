package sample

import (
	"encoding/binary"
	"math"
	"unsafe"

	nino "github.com/JasonXuDeveloper/Nino/runtimes/go/v4"
)

var le = binary.LittleEndian

// Class descriptors, set in init: a recursive type's functions refer to its descriptor.
var (
	integersClass          nino.Class[Integers]
	floatsClass            nino.Class[Floats]
	scalarsClass           nino.Class[Scalars]
	datesClass             nino.Class[Dates]
	enumsClass             nino.Class[Enums]
	bigValuesClass         nino.Class[BigValues]
	stringsClass           nino.Class[Strings]
	stringCollectionsClass nino.Class[StringCollections]
	bytesClass             nino.Class[Bytes]
	pointClass             nino.Class[Point]
	structsClass           nino.Class[Structs]
	outerClass             nino.Class[Outer]
	middleClass            nino.Class[Middle]
	innerClass             nino.Class[Inner]
	collectionsClass       nino.Class[Collections]
	nullablesClass         nino.Class[Nullables]
	nullableSequencesClass nino.Class[NullableSequences]
	ninoNullablesClass     nino.Class[NinoNullables]
	ninoNullableRunsClass  nino.Class[NinoNullableRuns]
	rawOptionalsClass      nino.Class[RawOptionals]
	emptyClass             nino.Class[Empty]
	emptiesClass           nino.Class[Empties]
)

func init() {
	integersClass = nino.Class[Integers]{Read: readIntegersBody, Write: writeIntegersBody, Deferrable: true}
	floatsClass = nino.Class[Floats]{Read: readFloatsBody, Write: writeFloatsBody, Deferrable: true}
	scalarsClass = nino.Class[Scalars]{Read: readScalarsBody, Write: writeScalarsBody, Deferrable: true}
	datesClass = nino.Class[Dates]{Read: readDatesBody, Write: writeDatesBody, Deferrable: true}
	enumsClass = nino.Class[Enums]{Read: readEnumsBody, Write: writeEnumsBody, Deferrable: true}
	bigValuesClass = nino.Class[BigValues]{Read: readBigValuesBody, Write: writeBigValuesBody, Deferrable: true}
	stringsClass = nino.Class[Strings]{Read: readStringsBody, Write: writeStringsBody, Deferrable: true}
	stringCollectionsClass = nino.Class[StringCollections]{Read: readStringCollectionsBody, Write: writeStringCollectionsBody, Deferrable: true}
	bytesClass = nino.Class[Bytes]{Read: readBytesBody, Write: writeBytesBody, Deferrable: true}
	pointClass = nino.Class[Point]{Read: readPointBody, Write: writePointBody, Deferrable: true}
	structsClass = nino.Class[Structs]{Read: readStructsBody, Write: writeStructsBody, Deferrable: true}
	outerClass = nino.Class[Outer]{Read: readOuterBody, Write: writeOuterBody, Deferrable: true}
	middleClass = nino.Class[Middle]{Read: readMiddleBody, Write: writeMiddleBody, Deferrable: true}
	innerClass = nino.Class[Inner]{Read: readInnerBody, Write: writeInnerBody, Deferrable: true}
	collectionsClass = nino.Class[Collections]{Read: readCollectionsBody, Write: writeCollectionsBody, Deferrable: true}
	nullablesClass = nino.Class[Nullables]{Read: readNullablesBody, Write: writeNullablesBody, Deferrable: true}
	nullableSequencesClass = nino.Class[NullableSequences]{Read: readNullableSequencesBody, Write: writeNullableSequencesBody, Deferrable: true}
	ninoNullablesClass = nino.Class[NinoNullables]{Read: readNinoNullablesBody, Write: writeNinoNullablesBody, Deferrable: true}
	ninoNullableRunsClass = nino.Class[NinoNullableRuns]{Read: readNinoNullableRunsBody, Write: writeNinoNullableRunsBody, Deferrable: true}
	rawOptionalsClass = nino.Class[RawOptionals]{Read: readRawOptionalsBody, Write: writeRawOptionalsBody, Deferrable: true}
	emptyClass = nino.Class[Empty]{Read: func(*nino.Reader, *Empty) {}, Write: func(*nino.Writer, *Empty) {}, Deferrable: true}
	emptiesClass = nino.Class[Empties]{Read: readEmptiesBody, Write: writeEmptiesBody, Deferrable: true}
}

// ---------------------------------------------------------------- Integers: one raw run of 62 bytes

func ReadIntegers(r *nino.Reader) *Integers       { return nino.ReadSealed(r, &integersClass) }
func WriteIntegers(w *nino.Writer, v *Integers)   { nino.WriteSealed(w, v, &integersClass) }
func ReadFloats(r *nino.Reader) *Floats           { return nino.ReadSealed(r, &floatsClass) }
func WriteFloats(w *nino.Writer, v *Floats)       { nino.WriteSealed(w, v, &floatsClass) }
func ReadScalars(r *nino.Reader) *Scalars         { return nino.ReadSealed(r, &scalarsClass) }
func WriteScalars(w *nino.Writer, v *Scalars)     { nino.WriteSealed(w, v, &scalarsClass) }
func ReadDates(r *nino.Reader) *Dates             { return nino.ReadSealed(r, &datesClass) }
func WriteDates(w *nino.Writer, v *Dates)         { nino.WriteSealed(w, v, &datesClass) }
func ReadEnums(r *nino.Reader) *Enums             { return nino.ReadSealed(r, &enumsClass) }
func WriteEnums(w *nino.Writer, v *Enums)         { nino.WriteSealed(w, v, &enumsClass) }
func ReadBigValues(r *nino.Reader) *BigValues     { return nino.ReadSealed(r, &bigValuesClass) }
func WriteBigValues(w *nino.Writer, v *BigValues) { nino.WriteSealed(w, v, &bigValuesClass) }
func ReadStrings(r *nino.Reader) *Strings         { return nino.ReadSealed(r, &stringsClass) }
func WriteStrings(w *nino.Writer, v *Strings)     { nino.WriteSealed(w, v, &stringsClass) }
func ReadStringCollections(r *nino.Reader) *StringCollections {
	return nino.ReadSealed(r, &stringCollectionsClass)
}
func WriteStringCollections(w *nino.Writer, v *StringCollections) {
	nino.WriteSealed(w, v, &stringCollectionsClass)
}
func ReadBytes(r *nino.Reader) *Bytes                 { return nino.ReadSealed(r, &bytesClass) }
func WriteBytes(w *nino.Writer, v *Bytes)             { nino.WriteSealed(w, v, &bytesClass) }
func ReadPoint(r *nino.Reader) *Point                 { return nino.ReadSealed(r, &pointClass) }
func WritePoint(w *nino.Writer, v *Point)             { nino.WriteSealed(w, v, &pointClass) }
func ReadStructs(r *nino.Reader) *Structs             { return nino.ReadSealed(r, &structsClass) }
func WriteStructs(w *nino.Writer, v *Structs)         { nino.WriteSealed(w, v, &structsClass) }
func ReadOuter(r *nino.Reader) *Outer                 { return nino.ReadSealed(r, &outerClass) }
func WriteOuter(w *nino.Writer, v *Outer)             { nino.WriteSealed(w, v, &outerClass) }
func ReadMiddle(r *nino.Reader) *Middle               { return nino.ReadSealed(r, &middleClass) }
func WriteMiddle(w *nino.Writer, v *Middle)           { nino.WriteSealed(w, v, &middleClass) }
func ReadInner(r *nino.Reader) *Inner                 { return nino.ReadSealed(r, &innerClass) }
func WriteInner(w *nino.Writer, v *Inner)             { nino.WriteSealed(w, v, &innerClass) }
func ReadCollections(r *nino.Reader) *Collections     { return nino.ReadSealed(r, &collectionsClass) }
func WriteCollections(w *nino.Writer, v *Collections) { nino.WriteSealed(w, v, &collectionsClass) }
func ReadNullables(r *nino.Reader) *Nullables         { return nino.ReadSealed(r, &nullablesClass) }
func WriteNullables(w *nino.Writer, v *Nullables)     { nino.WriteSealed(w, v, &nullablesClass) }
func ReadEmpty(r *nino.Reader) *Empty                 { return nino.ReadSealed(r, &emptyClass) }
func WriteEmpty(w *nino.Writer, v *Empty)             { nino.WriteSealed(w, v, &emptyClass) }
func ReadEmpties(r *nino.Reader) *Empties             { return nino.ReadSealed(r, &emptiesClass) }
func WriteEmpties(w *nino.Writer, v *Empties)         { nino.WriteSealed(w, v, &emptiesClass) }

func ReadNullableSequences(r *nino.Reader) *NullableSequences {
	return nino.ReadSealed(r, &nullableSequencesClass)
}
func WriteNullableSequences(w *nino.Writer, v *NullableSequences) {
	nino.WriteSealed(w, v, &nullableSequencesClass)
}

func ReadNinoNullables(r *nino.Reader) *NinoNullables { return nino.ReadSealed(r, &ninoNullablesClass) }
func WriteNinoNullables(w *nino.Writer, v *NinoNullables) {
	nino.WriteSealed(w, v, &ninoNullablesClass)
}
func ReadNinoNullableRuns(r *nino.Reader) *NinoNullableRuns {
	return nino.ReadSealed(r, &ninoNullableRunsClass)
}
func WriteNinoNullableRuns(w *nino.Writer, v *NinoNullableRuns) {
	nino.WriteSealed(w, v, &ninoNullableRunsClass)
}
func ReadRawOptionals(r *nino.Reader) *RawOptionals     { return nino.ReadSealed(r, &rawOptionalsClass) }
func WriteRawOptionals(w *nino.Writer, v *RawOptionals) { nino.WriteSealed(w, v, &rawOptionalsClass) }

func readIntegersBody(r *nino.Reader, v *Integers) {
	b := r.Take(62)
	if len(b) < 62 {
		return
	}
	v.I8 = int8(b[0])
	v.U8 = b[1]
	v.I16 = int16(le.Uint16(b[2:]))
	v.U16 = le.Uint16(b[4:])
	v.I32 = int32(le.Uint32(b[6:]))
	v.U32 = le.Uint32(b[10:])
	v.I64 = int64(le.Uint64(b[14:]))
	v.U64 = le.Uint64(b[22:])
	v.I128 = nino.Int128{Lo: le.Uint64(b[30:]), Hi: le.Uint64(b[38:])}
	v.U128 = nino.UInt128{Lo: le.Uint64(b[46:]), Hi: le.Uint64(b[54:])}
}

func writeIntegersBody(w *nino.Writer, v *Integers) {
	b := w.Extend(62)
	if len(b) < 62 {
		return
	}
	b[0] = byte(v.I8)
	b[1] = v.U8
	le.PutUint16(b[2:], uint16(v.I16))
	le.PutUint16(b[4:], v.U16)
	le.PutUint32(b[6:], uint32(v.I32))
	le.PutUint32(b[10:], v.U32)
	le.PutUint64(b[14:], uint64(v.I64))
	le.PutUint64(b[22:], v.U64)
	le.PutUint64(b[30:], v.I128.Lo)
	le.PutUint64(b[38:], v.I128.Hi)
	le.PutUint64(b[46:], v.U128.Lo)
	le.PutUint64(b[54:], v.U128.Hi)
}

func readFloatsBody(r *nino.Reader, v *Floats) {
	b := r.Take(14)
	if len(b) < 14 {
		return
	}
	v.F16 = nino.Half(le.Uint16(b))
	v.F32 = math.Float32frombits(le.Uint32(b[2:]))
	v.F64 = math.Float64frombits(le.Uint64(b[6:]))
}

func writeFloatsBody(w *nino.Writer, v *Floats) {
	b := w.Extend(14)
	if len(b) < 14 {
		return
	}
	le.PutUint16(b, uint16(v.F16))
	le.PutUint32(b[2:], math.Float32bits(v.F32))
	le.PutUint64(b[6:], math.Float64bits(v.F64))
}

// Values with invalid bit patterns (bool, decimal, DateOnly, TimeOnly, DateTime) are read one by one, each
// validated.
func readScalarsBody(r *nino.Reader, v *Scalars) {
	v.Flag = r.Bool()
	v.Char = r.Char()
	v.Decimal = r.Decimal()
	v.Guid = r.Guid()
	v.Span = r.TimeSpan()
	v.Date = r.DateOnly()
	v.Time = r.TimeOnly()
}

func writeScalarsBody(w *nino.Writer, v *Scalars) {
	w.Bool(v.Flag)
	w.Char(v.Char)
	w.Decimal(v.Decimal)
	w.Guid(v.Guid)
	w.TimeSpan(v.Span)
	w.DateOnly(v.Date)
	w.TimeOnly(v.Time)
}

func readDatesBody(r *nino.Reader, v *Dates) {
	v.Utc = r.DateTime()
	v.Local = r.DateTime()
	v.Unspecified = r.DateTime()
	v.Offset = r.DateTimeOffset()
}

func writeDatesBody(w *nino.Writer, v *Dates) {
	w.DateTime(v.Utc)
	w.DateTime(v.Local)
	w.DateTime(v.Unspecified)
	w.DateTimeOffset(v.Offset)
}

func readEnumsBody(r *nino.Reader, v *Enums) {
	if b := r.Take(39); len(b) == 39 {
		v.A = E8(b[0])
		v.B = EU8(b[1])
		v.C = E16(le.Uint16(b[2:]))
		v.D = EU16(le.Uint16(b[4:]))
		v.E = E32(le.Uint32(b[6:]))
		v.F = EU32(le.Uint32(b[10:]))
		v.G = E64(le.Uint64(b[14:]))
		v.H = EU64(le.Uint64(b[22:]))
		v.Flags = Permissions(b[30])
		v.Wide = WideFlags(le.Uint64(b[31:]))
	}
	v.Array = nino.ReadPrimitives[E32](r)
}

func writeEnumsBody(w *nino.Writer, v *Enums) {
	if b := w.Extend(39); len(b) == 39 {
		b[0] = byte(v.A)
		b[1] = byte(v.B)
		le.PutUint16(b[2:], uint16(v.C))
		le.PutUint16(b[4:], uint16(v.D))
		le.PutUint32(b[6:], uint32(v.E))
		le.PutUint32(b[10:], uint32(v.F))
		le.PutUint64(b[14:], uint64(v.G))
		le.PutUint64(b[22:], uint64(v.H))
		b[30] = byte(v.Flags)
		le.PutUint64(b[31:], uint64(v.Wide))
	}
	nino.WritePrimitives(w, v.Array)
}

func readBigValuesBody(r *nino.Reader, v *BigValues) {
	v.Big = r.BigInteger()
	v.Version = r.Version()
}

func writeBigValuesBody(w *nino.Writer, v *BigValues) {
	w.BigInteger(v.Big)
	w.Version(v.Version)
}

func readStringsBody(r *nino.Reader, v *Strings) {
	v.Text = r.StringPtr()
	v.Utf8 = r.UTF8Ptr()
}

func writeStringsBody(w *nino.Writer, v *Strings) {
	w.StringPtr(v.Text)
	w.UTF8Ptr(v.Utf8)
}

func readStringCollectionsBody(r *nino.Reader, v *StringCollections) {
	v.Array = readStringPtrs(r)
	v.List = readStringPtrs(r)
	v.Utf8A = r.UTF8Ptr()
	v.Plain = r.StringPtr()
	v.Utf8B = r.UTF8Ptr()
}

func writeStringCollectionsBody(w *nino.Writer, v *StringCollections) {
	nino.WriteStringPtrs(w, v.Array)
	nino.WriteStringPtrs(w, v.List)
	w.UTF8Ptr(v.Utf8A)
	w.StringPtr(v.Plain)
	w.UTF8Ptr(v.Utf8B)
}

func readBytesBody(r *nino.Reader, v *Bytes) {
	v.Array = r.ByteArray()
	v.List = r.ByteArray()
	v.Signed = nino.ReadPrimitives[int8](r)
}

func writeBytesBody(w *nino.Writer, v *Bytes) {
	w.ByteArray(v.Array)
	w.ByteArray(v.List)
	nino.WritePrimitives(w, v.Signed)
}

// ---------------------------------------------------------------- objects and raw structs

func readPointBody(r *nino.Reader, v *Point) {
	b := r.Take(8)
	if len(b) < 8 {
		return
	}
	v.X = int32(le.Uint32(b))
	v.Y = int32(le.Uint32(b[4:]))
}

func writePointBody(w *nino.Writer, v *Point) {
	b := w.Extend(8)
	if len(b) < 8 {
		return
	}
	le.PutUint32(b, uint32(v.X))
	le.PutUint32(b[4:], uint32(v.Y))
}

// Raw structs: decode and encode their canonical layout from and into exactly their bytes; the writer's bytes are
// cleared first, so padding is written as zeros. Padding is not checked when read (.NET ignores it).
//
// Where a raw struct's Go memory is its bytes (these constants, false on a 32-bit host that aligns an int64 to 4
// bytes), arrays of it are copied as one block on a little-endian host: read always, written when it has no padding.
const (
	asIsVec2   = unsafe.Sizeof(Vec2{}) == 8 && unsafe.Offsetof(Vec2{}.X) == 0 && unsafe.Offsetof(Vec2{}.Y) == 4
	asIsPadded = unsafe.Sizeof(Padded{}) == 16 && unsafe.Offsetof(Padded{}.A) == 0 && unsafe.Offsetof(Padded{}.B) == 8
	asIsMixed  = unsafe.Sizeof(Mixed{}) == 12 && unsafe.Offsetof(Mixed{}.A) == 0 && unsafe.Offsetof(Mixed{}.B) == 2 &&
		unsafe.Offsetof(Mixed{}.C) == 4 && unsafe.Offsetof(Mixed{}.D) == 8
)

func decodeVec2(_ *nino.Reader, b []byte) Vec2 {
	_ = b[7]
	return Vec2{math.Float32frombits(le.Uint32(b)), math.Float32frombits(le.Uint32(b[4:]))}
}

func encodeVec2(b []byte, v Vec2) {
	_ = b[7]
	le.PutUint32(b, math.Float32bits(v.X))
	le.PutUint32(b[4:], math.Float32bits(v.Y))
}

func decodePadded(_ *nino.Reader, b []byte) Padded {
	_ = b[15]
	return Padded{A: b[0], B: int64(le.Uint64(b[8:]))}
}

func encodePadded(b []byte, v Padded) {
	_ = b[15]
	b[0] = v.A
	le.PutUint64(b[8:], uint64(v.B))
}

func decodeMixed(_ *nino.Reader, b []byte) Mixed {
	_ = b[11]
	return Mixed{A: b[0], B: int16(le.Uint16(b[2:])), C: int32(le.Uint32(b[4:])), D: b[8]}
}

func encodeMixed(b []byte, v Mixed) {
	_ = b[11]
	b[0] = v.A
	le.PutUint16(b[2:], uint16(v.B))
	le.PutUint32(b[4:], uint32(v.C))
	b[8] = v.D
}

func decodePacked(_ *nino.Reader, b []byte) Packed {
	_ = b[10]
	return Packed{A: b[0], B: int64(le.Uint64(b[1:])), C: int16(le.Uint16(b[9:]))}
}

func encodePacked(b []byte, v Packed) {
	_ = b[10]
	b[0] = v.A
	le.PutUint64(b[1:], uint64(v.B))
	le.PutUint16(b[9:], uint16(v.C))
}

func decodeSized(_ *nino.Reader, b []byte) Sized {
	_ = b[15]
	return Sized{A: int32(le.Uint32(b))}
}

func encodeSized(b []byte, v Sized) {
	_ = b[15]
	le.PutUint32(b, uint32(v.A))
}

func decodeNested(r *nino.Reader, b []byte) Nested {
	_ = b[31]
	return Nested{
		Inner:    decodePadded(r, b[:16]),
		Position: decodeVec2(r, b[16:24]),
		Kind:     EU8(b[24]),
		// A bool inside a raw value is checked like any other (.NET copies it as it is).
		Flag: r.BoolAt(b[25]),
	}
}

func encodeNested(b []byte, v Nested) {
	_ = b[31]
	encodePadded(b[:16], v.Inner)
	encodeVec2(b[16:24], v.Position)
	b[24] = byte(v.Kind)
	if v.Flag {
		b[25] = 1
	}
}

func readLabel(r *nino.Reader) (v Label) {
	v.Name = r.StringPtr()
	v.Weight = r.I32()
	return v
}

func writeLabel(w *nino.Writer, v Label) {
	w.StringPtr(v.Name)
	w.I32(v.Weight)
}

func readStructsBody(r *nino.Reader, v *Structs) {
	v.Vec = readVec2(r)
	v.Padded = readPadded(r)
	v.Mixed = readMixed(r)
	v.Packed = readPacked(r)
	v.Sized = readSized(r)
	v.Nested = readNested(r)
	v.Label = readLabel(r)
	v.VecArray = readVec2s(r)
	v.PaddedList = readPaddeds(r)
	v.MixedArray = readMixeds(r)
	v.Labels = readLabels(r)
	v.RawTuple.Item1 = r.U8()
	v.RawTuple.Item2 = r.I64()
	v.Tuple.Item1 = r.I32()
	v.Tuple.Item2 = r.StringPtr()
	v.Pair.Key = r.StringPtr()
	v.Pair.Value = readVec2(r)
}

func writeStructsBody(w *nino.Writer, v *Structs) {
	writeVec2(w, v.Vec)
	writePadded(w, v.Padded)
	writeMixed(w, v.Mixed)
	writePacked(w, v.Packed)
	writeSized(w, v.Sized)
	writeNested(w, v.Nested)
	writeLabel(w, v.Label)
	writeVec2s(w, v.VecArray)
	writePaddeds(w, v.PaddedList)
	writeMixeds(w, v.MixedArray)
	writeLabels(w, v.Labels)
	w.U8(v.RawTuple.Item1)
	w.I64(v.RawTuple.Item2)
	w.I32(v.Tuple.Item1)
	w.StringPtr(v.Tuple.Item2)
	w.StringPtr(v.Pair.Key)
	writeVec2(w, v.Pair.Value)
}

func readOuterBody(r *nino.Reader, v *Outer) {
	v.Name = r.StringPtr()
	v.Point = ReadPoint(r)
	v.Middle = ReadMiddle(r)
}

func writeOuterBody(w *nino.Writer, v *Outer) {
	w.StringPtr(v.Name)
	WritePoint(w, v.Point)
	WriteMiddle(w, v.Middle)
}

func readMiddleBody(r *nino.Reader, v *Middle) {
	v.First = ReadPoint(r)
	v.Second = ReadPoint(r)
	v.Inner = ReadInner(r)
}

func writeMiddleBody(w *nino.Writer, v *Middle) {
	WritePoint(w, v.First)
	WritePoint(w, v.Second)
	WriteInner(w, v.Inner)
}

func readInnerBody(r *nino.Reader, v *Inner) {
	v.Value = r.I64()
	v.Text = r.StringPtr()
	v.Point = ReadPoint(r)
}

func writeInnerBody(w *nino.Writer, v *Inner) {
	w.I64(v.Value)
	w.StringPtr(v.Text)
	WritePoint(w, v.Point)
}

// ---------------------------------------------------------------- collections

// keyString reads a string dictionary key: null is invalid (.NET's dictionaries reject a null key).
func keyString(r *nino.Reader) string {
	s, ok := r.NullableString()
	if !ok && !r.Failed() {
		r.Fail(nino.CodeInvalidData, "null dictionary key")
	}
	return s
}

// readStringSet reads a HashSet<string> in the order of the data: a string (or null) read twice fails.
func readStringSet(r *nino.Reader) []*string { return nino.CheckUniqueStrings(r, readStringPtrs(r)) }

func readStringList(r *nino.Reader) []*string { return readStringPtrs(r) }

func writeStringList(w *nino.Writer, v []*string) { nino.WriteStringPtrs(w, v) }

// readGrid reads a 2-dimensional array's lengths (nil for null) and makes its items, which the caller reads.
func readGrid[T any](r *nino.Reader, minSize int) *Grid[T] {
	s, ok := r.ReadShape(2, minSize)
	if !ok {
		return nil
	}
	// ReadShape checked the element count against the bytes left.
	return &Grid[T]{Lengths: [2]int{s.Dims[0], s.Dims[1]}, Items: make([]T, s.Total)}
}

// writeGrid writes a 2-dimensional array's lengths and reports whether its items follow (not null, lengths that
// match them).
func writeGrid[T any](w *nino.Writer, g *Grid[T]) bool {
	if g == nil {
		w.NullLength()
		return false
	}
	if g.Lengths[0] < 0 || g.Lengths[1] < 0 || len(g.Items) != g.Lengths[0]*g.Lengths[1] {
		w.Fail(nino.CodeInvalidValue, "grid lengths do not match its items")
		return false
	}
	w.WriteShape(g.Lengths[0], g.Lengths[1])
	return true
}

func readIntGrid(r *nino.Reader) *Grid[int32] {
	g := readGrid[int32](r, 4)
	if g == nil {
		return nil
	}
	for i := range g.Items {
		g.Items[i] = r.I32()
		if r.Failed() {
			return nil
		}
	}
	return g
}

func writeIntGrid(w *nino.Writer, g *Grid[int32]) {
	if writeGrid(w, g) {
		for _, e := range g.Items {
			w.I32(e)
		}
	}
}

func readStringGrid(r *nino.Reader) *Grid[*string] {
	g := readGrid[*string](r, 1)
	if g == nil {
		return nil
	}
	for i := range g.Items {
		g.Items[i] = r.StringPtr()
		if r.Failed() {
			return nil
		}
	}
	return g
}

func writeStringGrid(w *nino.Writer, g *Grid[*string]) {
	if writeGrid(w, g) {
		for _, e := range g.Items {
			w.StringPtr(e)
		}
	}
}

func readCollectionsBody(r *nino.Reader, v *Collections) {
	v.Ints = nino.ReadPrimitives[int32](r)
	v.IntList = nino.ReadPrimitives[int32](r)
	v.IntSet = nino.CheckUniqueValues(r, nino.ReadPrimitives[int32](r))
	v.Longs = nino.ReadPrimitives[int64](r)
	v.Doubles = nino.ReadPrimitives[float64](r)
	v.Bools = nino.ReadBools(r)
	v.Chars = nino.ReadPrimitives[uint16](r)
	v.Strings = readStringList(r)
	v.StringSet = readStringSet(r)
	v.Points = readPoints(r)
	v.PointList = readPoints(r)
	v.IntMap = nino.ReadPrimitiveEntries[int32, int32](r)
	v.StringMap = readStringStringPtrEntries(r)
	v.PointMap = readStringPointEntries(r)
	v.ListMap = readI32StringListEntries(r)
	v.SortedInts = readI32StringPtrEntries(r)
	v.SortedStrings = readStringI32Entries(r)
	v.Nested = readInt32Lists(r)
	v.Jagged = readInt32Lists(r)
	v.Grid = readIntGrid(r)
	v.StringGrid = readStringGrid(r)
}

func writeCollectionsBody(w *nino.Writer, v *Collections) {
	nino.WritePrimitives(w, v.Ints)
	nino.WritePrimitives(w, v.IntList)
	nino.WritePrimitives(w, v.IntSet)
	nino.WritePrimitives(w, v.Longs)
	nino.WritePrimitives(w, v.Doubles)
	nino.WriteBools(w, v.Bools)
	nino.WritePrimitives(w, v.Chars)
	writeStringList(w, v.Strings)
	writeStringList(w, v.StringSet)
	writePoints(w, v.Points)
	writePoints(w, v.PointList)
	nino.WritePrimitiveEntries(w, v.IntMap)
	writeStringStringPtrEntries(w, v.StringMap)
	writeStringPointEntries(w, v.PointMap)
	writeI32StringListEntries(w, v.ListMap)
	writeI32StringPtrEntries(w, v.SortedInts)
	writeStringI32Entries(w, v.SortedStrings)
	writeInt32Lists(w, v.Nested)
	writeInt32Lists(w, v.Jagged)
	writeIntGrid(w, v.Grid)
	writeStringGrid(w, v.StringGrid)
}

// ---------------------------------------------------------------- nullables

// Nullable<T> members: a presence byte, then T.

func readNullableInt32(r *nino.Reader) *int32 {
	if !r.Present() {
		return nil
	}
	x := r.I32()
	return &x
}

func writeNullableInt32(w *nino.Writer, v *int32) {
	w.Present(v != nil)
	if v != nil {
		w.I32(*v)
	}
}

func readNullableInt64(r *nino.Reader) *int64 {
	if !r.Present() {
		return nil
	}
	x := r.I64()
	return &x
}

func writeNullableInt64(w *nino.Writer, v *int64) {
	w.Present(v != nil)
	if v != nil {
		w.I64(*v)
	}
}

// A raw T? as the element of any sequence (an array, a list, a set, a grid, nested ones) is a slot of a fixed size
// (spec §6.2), a nino.NullableSlot[T]: the flag, padding up to T's alignment, then T (zeros when null). Slots of a
// number are one block (nino.ReadNullableSlots); any other is decoded at its offsets.

func decodeSlotInt32(r *nino.Reader, b []byte) nino.NullableSlot[int32] {
	_ = b[7]
	if !r.NinoNullableAt(b[:4], b[4:8]) {
		return nino.NullableSlot[int32]{}
	}
	return nino.NullableSlot[int32]{HasValue: true, Value: int32(le.Uint32(b[4:]))}
}

func encodeSlotInt32(b []byte, v nino.NullableSlot[int32]) {
	_ = b[7]
	if v.HasValue {
		b[0] = 1
		x := v.Value
		le.PutUint32(b[4:], uint32(x))
	}
}

// A raw struct holds its T? fields as pointers, each the same slot at the field's offset.

func decodeStrideInt64(r *nino.Reader, b []byte) *int64 {
	_ = b[15]
	if !r.NinoNullableAt(b[:8], b[8:16]) {
		return nil
	}
	x := int64(le.Uint64(b[8:]))
	return &x
}

func encodeStrideInt64(b []byte, v *int64) {
	_ = b[15]
	if v != nil {
		b[0] = 1
		le.PutUint64(b[8:], uint64(*v))
	}
}

func decodeSlotPadded(r *nino.Reader, b []byte) nino.NullableSlot[Padded] {
	_ = b[23]
	if !r.NinoNullableAt(b[:8], b[8:24]) {
		return nino.NullableSlot[Padded]{}
	}
	return nino.NullableSlot[Padded]{HasValue: true, Value: decodePadded(r, b[8:24])}
}

func encodeSlotPadded(b []byte, v nino.NullableSlot[Padded]) {
	_ = b[23]
	if v.HasValue {
		b[0] = 1
		x := v.Value
		encodePadded(b[8:24], x)
	}
}

// decimalAt is the decimal at the start of b, checked as (*nino.Reader).Decimal checks one.
func decimalAt(r *nino.Reader, b []byte) nino.Decimal {
	x := nino.DecimalAt(b)
	if !x.Valid() {
		r.Fail(nino.CodeInvalidData, "invalid decimal")
		return nino.Decimal{}
	}
	return x
}

func decodeStrideDecimal(r *nino.Reader, b []byte) *nino.Decimal {
	_ = b[23]
	if !r.NinoNullableAt(b[:8], b[8:24]) {
		return nil
	}
	x := decimalAt(r, b[8:])
	return &x
}

func encodeStrideDecimal(b []byte, v *nino.Decimal) {
	_ = b[23]
	if v != nil {
		b[0] = 1
		v.Put(b[8:])
	}
}

var nullableSlotRunsClass = nino.Class[NullableSlotRuns]{
	Deferrable: true,
	Read: func(r *nino.Reader, v *NullableSlotRuns) {
		v.LongArray = nino.ReadNullableSlots[int64](r)
		v.DecimalArray = nino.ReadRaw(r, 24, false, nil, func(r *nino.Reader, b []byte) nino.NullableSlot[nino.Decimal] {
			if !r.NinoNullableAt(b[:8], b[8:24]) {
				return nino.NullableSlot[nino.Decimal]{}
			}
			return nino.NullableSlotOf(decimalAt(r, b[8:24]))
		})
		v.IntList = nino.ReadNullableSlots[int32](r)
	},
	Write: func(w *nino.Writer, v *NullableSlotRuns) {
		nino.WriteNullableSlots(w, v.LongArray)
		nino.WriteRaw(w, v.DecimalArray, 24, false, nil, nil, func(b []byte, slot nino.NullableSlot[nino.Decimal]) {
			if slot.HasValue {
				b[0] = 1
				slot.Value.Put(b[8:24])
			}
		})
		nino.WriteNullableSlots(w, v.IntList)
	},
}

func ReadNullableSlotRuns(r *nino.Reader) *NullableSlotRuns {
	return nino.ReadSealed(r, &nullableSlotRunsClass)
}

func WriteNullableSlotRuns(w *nino.Writer, v *NullableSlotRuns) {
	nino.WriteSealed(w, v, &nullableSlotRunsClass)
}

func readNullablesBody(r *nino.Reader, v *Nullables) {
	v.Int = readNullableInt32(r)
	if r.Present() {
		x := r.I64()
		v.Long = &x
	}
	if r.Present() {
		x := r.F64()
		v.Double = &x
	}
	if r.Present() {
		x := r.Bool()
		v.Bool = &x
	}
	if r.Present() {
		x := r.Guid()
		v.Guid = &x
	}
	if r.Present() {
		x := E16(r.I16())
		v.Enum = &x
	}
	if r.Present() {
		x := readVec2(r)
		v.Vec = &x
	}
	if r.Present() {
		x := readPadded(r)
		v.Padded = &x
	}
	if r.Present() {
		x := readLabel(r)
		v.Label = &x
	}
	v.IntArray = nino.ReadNullableSlots[int32](r)
	v.LongList = nino.ReadNullableSlots[int64](r)
	v.PaddedArray = readSlotPaddeds(r)
	v.Map = readI32NullableInt32Entries(r)
}

func writeNullablesBody(w *nino.Writer, v *Nullables) {
	writeNullableInt32(w, v.Int)
	if w.Present(v.Long != nil); v.Long != nil {
		w.I64(*v.Long)
	}
	if w.Present(v.Double != nil); v.Double != nil {
		w.F64(*v.Double)
	}
	if w.Present(v.Bool != nil); v.Bool != nil {
		w.Bool(*v.Bool)
	}
	if w.Present(v.Guid != nil); v.Guid != nil {
		w.Guid(*v.Guid)
	}
	if w.Present(v.Enum != nil); v.Enum != nil {
		w.I16(int16(*v.Enum))
	}
	if w.Present(v.Vec != nil); v.Vec != nil {
		writeVec2(w, *v.Vec)
	}
	if w.Present(v.Padded != nil); v.Padded != nil {
		writePadded(w, *v.Padded)
	}
	if w.Present(v.Label != nil); v.Label != nil {
		writeLabel(w, *v.Label)
	}
	nino.WriteNullableSlots(w, v.IntArray)
	nino.WriteNullableSlots(w, v.LongList)
	writeSlotPaddeds(w, v.PaddedArray)
	writeI32NullableInt32Entries(w, v.Map)
}

// Sets of a raw T? are the slots of an array of them (nino.ReadNullableSlots), checked for an element read twice, null
// included (nino.CheckUniqueValues); a grid's elements are the same slots, read
// one after another as every grid's elements are.

func readSlotInt32Set(r *nino.Reader) []nino.NullableSlot[int32] {
	return nino.CheckUniqueValues(r, nino.ReadNullableSlots[int32](r))
}

func readSlotInt32(r *nino.Reader) nino.NullableSlot[int32] {
	var v nino.NullableSlot[int32]
	if b := r.Take(8); len(b) == 8 {
		v = decodeSlotInt32(r, b)
	}
	return v
}

func writeSlotInt32(w *nino.Writer, v nino.NullableSlot[int32]) {
	if b := w.ExtendZero(8); len(b) == 8 {
		encodeSlotInt32(b, v)
	}
}

func readSlotPadded(r *nino.Reader) nino.NullableSlot[Padded] {
	var v nino.NullableSlot[Padded]
	if b := r.Take(24); len(b) == 24 {
		v = decodeSlotPadded(r, b)
	}
	return v
}

func writeSlotPadded(w *nino.Writer, v nino.NullableSlot[Padded]) {
	if b := w.ExtendZero(24); len(b) == 24 {
		encodeSlotPadded(b, v)
	}
}

func readSlotInt32Grid(r *nino.Reader) *Grid[nino.NullableSlot[int32]] {
	g := readGrid[nino.NullableSlot[int32]](r, 8)
	if g == nil {
		return nil
	}
	for i := range g.Items {
		g.Items[i] = readSlotInt32(r)
		if r.Failed() {
			return nil
		}
	}
	return g
}

func writeSlotInt32Grid(w *nino.Writer, g *Grid[nino.NullableSlot[int32]]) {
	if writeGrid(w, g) {
		for _, e := range g.Items {
			writeSlotInt32(w, e)
		}
	}
}

func readSlotPaddedGrid(r *nino.Reader) *Grid[nino.NullableSlot[Padded]] {
	g := readGrid[nino.NullableSlot[Padded]](r, 24)
	if g == nil {
		return nil
	}
	for i := range g.Items {
		g.Items[i] = readSlotPadded(r)
		if r.Failed() {
			return nil
		}
	}
	return g
}

func writeSlotPaddedGrid(w *nino.Writer, g *Grid[nino.NullableSlot[Padded]]) {
	if writeGrid(w, g) {
		for _, e := range g.Items {
			writeSlotPadded(w, e)
		}
	}
}

func readNullableSequencesBody(r *nino.Reader, v *NullableSequences) {
	v.IntSet = readSlotInt32Set(r)
	v.LongSet = nino.CheckUniqueValues(r, nino.ReadNullableSlots[int64](r))
	v.Grid = readSlotInt32Grid(r)
	v.PaddedGrid = readSlotPaddedGrid(r)
	v.Nested = readSlotInt32Sets(r)
	v.Values = readI32NullableInt64Entries(r)
	v.Pairs = readI32NullableInt32Pairs(r)
}

func writeNullableSequencesBody(w *nino.Writer, v *NullableSequences) {
	nino.WriteNullableSlots(w, v.IntSet)
	nino.WriteNullableSlots(w, v.LongSet)
	writeSlotInt32Grid(w, v.Grid)
	writeSlotPaddedGrid(w, v.PaddedGrid)
	writeSlotInt32Sets(w, v.Nested)
	writeI32NullableInt64Entries(w, v.Values)
	writeI32NullableInt32Entries(w, v.Pairs)
}

// ---------------------------------------------------------------- NinoNullable<T>: its memory, a raw struct

// A NinoNullable<T> is 2 x size(T) bytes wherever it is: the presence (a whole T: 0 or 1 in its first byte, zeros
// above), then the value (zeros when absent). nino.Reader.NinoNullableAt checks both halves; a run of a number is
// one block (nino.ReadNinoNullables).

func decodeNinoNullableInt32(r *nino.Reader, b []byte) nino.NinoNullable[int32] {
	_ = b[7]
	if !r.NinoNullableAt(b[0:4], b[4:8]) {
		return nino.NinoNullable[int32]{}
	}
	x := int32(le.Uint32(b[4:]))
	return nino.NinoNullableOf(x)
}

func encodeNinoNullableInt32(b []byte, v nino.NinoNullable[int32]) {
	_ = b[7]
	if v.HasValue {
		b[0] = 1
		le.PutUint32(b[4:], uint32(v.Value))
	}
}

func decodeNinoNullableInt64(r *nino.Reader, b []byte) nino.NinoNullable[int64] {
	_ = b[15]
	if !r.NinoNullableAt(b[0:8], b[8:16]) {
		return nino.NinoNullable[int64]{}
	}
	x := int64(le.Uint64(b[8:]))
	return nino.NinoNullableOf(x)
}

func encodeNinoNullableInt64(b []byte, v nino.NinoNullable[int64]) {
	_ = b[15]
	if v.HasValue {
		b[0] = 1
		le.PutUint64(b[8:], uint64(v.Value))
	}
}

func decodeNinoNullableGuid(r *nino.Reader, b []byte) nino.NinoNullable[nino.Guid] {
	_ = b[31]
	if !r.NinoNullableAt(b[0:16], b[16:32]) {
		return nino.NinoNullable[nino.Guid]{}
	}
	x := nino.Guid(b[16:32])
	return nino.NinoNullableOf(x)
}

func encodeNinoNullableGuid(b []byte, v nino.NinoNullable[nino.Guid]) {
	_ = b[31]
	if v.HasValue {
		b[0] = 1
		copy(b[16:], v.Value[:])
	}
}

func decodeNinoNullablePadded(r *nino.Reader, b []byte) nino.NinoNullable[Padded] {
	_ = b[31]
	if !r.NinoNullableAt(b[0:16], b[16:32]) {
		return nino.NinoNullable[Padded]{}
	}
	x := decodePadded(r, b[16:32])
	return nino.NinoNullableOf(x)
}

func encodeNinoNullablePadded(b []byte, v nino.NinoNullable[Padded]) {
	_ = b[31]
	if v.HasValue {
		b[0] = 1
		encodePadded(b[16:32], v.Value)
	}
}

func decodeNinoNullableDecimal(r *nino.Reader, b []byte) nino.NinoNullable[nino.Decimal] {
	_ = b[31]
	if !r.NinoNullableAt(b[0:16], b[16:32]) {
		return nino.NinoNullable[nino.Decimal]{}
	}
	return nino.NinoNullableOf(decimalAt(r, b[16:]))
}

func encodeNinoNullableDecimal(b []byte, v nino.NinoNullable[nino.Decimal]) {
	_ = b[31]
	if v.HasValue {
		b[0] = 1
		v.Value.Put(b[16:])
	}
}

// NinoNullableFields: Tag, 3 bytes of padding, Count at 4 (8 bytes), 4 bytes of padding, Price at 16 (32 bytes).
func decodeNinoNullableFields(r *nino.Reader, b []byte) NinoNullableFields {
	_ = b[47]
	return NinoNullableFields{Tag: b[0], Count: decodeNinoNullableInt32(r, b[4:12]), Price: decodeNinoNullableDecimal(r, b[16:48])}
}

func encodeNinoNullableFields(b []byte, v NinoNullableFields) {
	_ = b[47]
	b[0] = v.Tag
	encodeNinoNullableInt32(b[4:12], v.Count)
	encodeNinoNullableDecimal(b[16:48], v.Price)
}

// RawOptional: a raw struct's nullables are the slots they are in a sequence, at the offsets .NET's memory gives
// them: Id, 4 bytes of padding, Total at 8 (16 bytes), Price at 24 (24 bytes), Count at 48 (8 bytes).
func decodeRawOptional(r *nino.Reader, b []byte) RawOptional {
	_ = b[55]
	return RawOptional{
		Id:    int32(le.Uint32(b)),
		Total: decodeStrideInt64(r, b[8:24]),
		Price: decodeStrideDecimal(r, b[24:48]),
		Count: decodeNinoNullableInt32(r, b[48:56]),
	}
}

func encodeRawOptional(b []byte, v RawOptional) {
	_ = b[55]
	le.PutUint32(b, uint32(v.Id))
	encodeStrideInt64(b[8:24], v.Total)
	encodeStrideDecimal(b[24:48], v.Price)
	encodeNinoNullableInt32(b[48:56], v.Count)
}

// A repeated field (spec §5.2) is its values one after another, without a length: an array.

func decodeThreeInts(_ *nino.Reader, b []byte) ThreeInts {
	_ = b[11]
	return ThreeInts{[3]int32{int32(le.Uint32(b)), int32(le.Uint32(b[4:])), int32(le.Uint32(b[8:]))}}
}

func encodeThreeInts(b []byte, v ThreeInts) {
	_ = b[11]
	le.PutUint32(b, uint32(v.Item[0]))
	le.PutUint32(b[4:], uint32(v.Item[1]))
	le.PutUint32(b[8:], uint32(v.Item[2]))
}

func decodeHoldsInline(r *nino.Reader, b []byte) HoldsInline {
	_ = b[19]
	return HoldsInline{Before: b[0], Values: decodeThreeInts(r, b[4:16]), After: int32(le.Uint32(b[16:]))}
}

func encodeHoldsInline(b []byte, v HoldsInline) {
	_ = b[19]
	b[0] = v.Before
	encodeThreeInts(b[4:16], v.Values)
	le.PutUint32(b[16:], uint32(v.After))
}

func decodeThreeShorts(b []byte) [3]int16 {
	_ = b[5]
	return [3]int16{int16(le.Uint16(b)), int16(le.Uint16(b[2:])), int16(le.Uint16(b[4:]))}
}

func encodeThreeShorts(b []byte, v [3]int16) {
	_ = b[5]
	le.PutUint16(b, uint16(v[0]))
	le.PutUint16(b[2:], uint16(v[1]))
	le.PutUint16(b[4:], uint16(v[2]))
}

// decodeTwoBools checks each of them, as every bool of a raw value.
func decodeTwoBools(r *nino.Reader, b []byte) [2]bool {
	_ = b[1]
	return [2]bool{r.BoolAt(b[0]), r.BoolAt(b[1])}
}

func encodeTwoBools(b []byte, v [2]bool) {
	_ = b[1]
	for i, flag := range v {
		if flag {
			b[i] = 1
		}
	}
}

func decodeHoldsBuffers(r *nino.Reader, b []byte) HoldsBuffers {
	_ = b[23]
	return HoldsBuffers{Before: b[0], Values: decodeThreeShorts(b[2:8]), Flags: decodeTwoBools(r, b[8:10]), After: int64(le.Uint64(b[16:]))}
}

func encodeHoldsBuffers(b []byte, v HoldsBuffers) {
	_ = b[23]
	b[0] = v.Before
	encodeThreeShorts(b[2:8], v.Values)
	encodeTwoBools(b[8:10], v.Flags)
	le.PutUint64(b[16:], uint64(v.After))
}

func readBufferedLabel(r *nino.Reader) (v BufferedLabel) {
	if b := r.Take(7); len(b) == 7 {
		v.Id = b[0]
		v.Values = decodeThreeShorts(b[1:])
	}
	v.Name = r.StringPtr()
	if b := r.Take(2); len(b) == 2 {
		v.Flags = decodeTwoBools(r, b)
	}
	return v
}

func writeBufferedLabel(w *nino.Writer, v BufferedLabel) {
	if b := w.Extend(7); len(b) == 7 {
		b[0] = v.Id
		encodeThreeShorts(b[1:], v.Values)
	}
	w.StringPtr(v.Name)
	if b := w.ExtendZero(2); len(b) == 2 {
		encodeTwoBools(b, v.Flags)
	}
}

func readRawOptionalsBody(r *nino.Reader, v *RawOptionals) {
	v.One = readRawOptional(r)
	v.Array = readRawOptionalSlice(r)
	v.List = readRawOptionalSlice(r)
	if r.Present() {
		x := readRawOptional(r)
		v.Maybe = &x
	}
}

func writeRawOptionalsBody(w *nino.Writer, v *RawOptionals) {
	writeRawOptional(w, v.One)
	writeRawOptionalSlice(w, v.Array)
	writeRawOptionalSlice(w, v.List)
	if w.Present(v.Maybe != nil); v.Maybe != nil {
		writeRawOptional(w, *v.Maybe)
	}
}

func readNinoNullablesBody(r *nino.Reader, v *NinoNullables) {
	v.Long = readNinoNullableInt64(r)
	v.Decimal = readNinoNullableDecimal(r)
	v.Guid = readNinoNullableGuid(r)
	v.Padded = readNinoNullablePadded(r)
	v.LongArray = nino.ReadNinoNullables[int64](r)
	v.LongList = nino.ReadNinoNullables[int64](r)
	v.DecimalArray = readNinoNullableDecimals(r)
	v.DecimalList = readNinoNullableDecimals(r)
	v.GuidArray = readNinoNullableGuids(r)
	v.GuidList = readNinoNullableGuids(r)
	v.PaddedArray = readNinoNullablePaddeds(r)
	v.PaddedList = readNinoNullablePaddeds(r)
	v.GuidQueue = readNinoNullableGuids(r)
	v.DecimalMap = readI32NinoNullableDecimalEntries(r)
	v.Fields = readNinoNullableFields(r)
	v.FieldsArray = readNinoNullableFieldsSlice(r)
}

func writeNinoNullablesBody(w *nino.Writer, v *NinoNullables) {
	writeNinoNullableInt64(w, v.Long)
	writeNinoNullableDecimal(w, v.Decimal)
	writeNinoNullableGuid(w, v.Guid)
	writeNinoNullablePadded(w, v.Padded)
	nino.WriteNinoNullables(w, v.LongArray)
	nino.WriteNinoNullables(w, v.LongList)
	writeNinoNullableDecimals(w, v.DecimalArray)
	writeNinoNullableDecimals(w, v.DecimalList)
	writeNinoNullableGuids(w, v.GuidArray)
	writeNinoNullableGuids(w, v.GuidList)
	writeNinoNullablePaddeds(w, v.PaddedArray)
	writeNinoNullablePaddeds(w, v.PaddedList)
	writeNinoNullableGuids(w, v.GuidQueue)
	writeI32NinoNullableDecimalEntries(w, v.DecimalMap)
	writeNinoNullableFields(w, v.Fields)
	writeNinoNullableFieldsSlice(w, v.FieldsArray)
}

func readNinoNullableRunsBody(r *nino.Reader, v *NinoNullableRuns) {
	v.LongArray = nino.ReadNinoNullables[int64](r)
	v.LongList = nino.ReadNinoNullables[int64](r)
	v.IntArray = nino.ReadNinoNullables[int32](r)
	v.ByteList = nino.ReadNinoNullables[uint8](r)
}

func writeNinoNullableRunsBody(w *nino.Writer, v *NinoNullableRuns) {
	nino.WriteNinoNullables(w, v.LongArray)
	nino.WriteNinoNullables(w, v.LongList)
	nino.WriteNinoNullables(w, v.IntArray)
	nino.WriteNinoNullables(w, v.ByteList)
}

// ---------------------------------------------------------------- empties

// An empty struct is one byte (.NET gives it size 1); its value is not checked.
func readEmptyStruct(r *nino.Reader) EmptyStruct {
	r.Skip(1)
	return EmptyStruct{}
}

func writeEmptyStruct(w *nino.Writer, _ EmptyStruct) { w.U8(0) }

func readEmptiesBody(r *nino.Reader, v *Empties) {
	v.Class = ReadEmpty(r)
	v.Struct = readEmptyStruct(r)
	v.Structs = readEmptyStructs(r)
	v.Classes = readEmpties(r)
}

func writeEmptiesBody(w *nino.Writer, v *Empties) {
	WriteEmpty(w, v.Class)
	writeEmptyStruct(w, v.Struct)
	writeEmptyStructs(w, v.Structs)
	writeEmpties(w, v.Classes)
}

// Structs at the top level: no header.

func ReadVec2(r *nino.Reader) Vec2                   { return readVec2(r) }
func WriteVec2(w *nino.Writer, v Vec2)               { writeVec2(w, v) }
func ReadPadded(r *nino.Reader) Padded               { return readPadded(r) }
func WritePadded(w *nino.Writer, v Padded)           { writePadded(w, v) }
func ReadNested(r *nino.Reader) Nested               { return readNested(r) }
func WriteNested(w *nino.Writer, v Nested)           { writeNested(w, v) }
func ReadRawOptional(r *nino.Reader) RawOptional     { return readRawOptional(r) }
func WriteRawOptional(w *nino.Writer, v RawOptional) { writeRawOptional(w, v) }
func ReadLabel(r *nino.Reader) Label                 { return readLabel(r) }
func WriteLabel(w *nino.Writer, v Label)             { writeLabel(w, v) }
func ReadEmptyStruct(r *nino.Reader) EmptyStruct     { return readEmptyStruct(r) }
func WriteEmptyStruct(w *nino.Writer, v EmptyStruct) { writeEmptyStruct(w, v) }

func ReadQuad(r *nino.Reader) (v Quad) {
	nino.ReadPrimitivesInto(r, v.Item[:])
	return v
}
func WriteQuad(w *nino.Writer, v Quad)                   { nino.WritePrimitivesRaw(w, v.Item[:]) }
func ReadHoldsInline(r *nino.Reader) HoldsInline         { return readHoldsInline(r) }
func WriteHoldsInline(w *nino.Writer, v HoldsInline)     { writeHoldsInline(w, v) }
func ReadHoldsBuffers(r *nino.Reader) HoldsBuffers       { return readHoldsBuffers(r) }
func WriteHoldsBuffers(w *nino.Writer, v HoldsBuffers)   { writeHoldsBuffers(w, v) }
func ReadBufferedLabel(r *nino.Reader) BufferedLabel     { return readBufferedLabel(r) }
func WriteBufferedLabel(w *nino.Writer, v BufferedLabel) { writeBufferedLabel(w, v) }
