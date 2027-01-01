package nino

import "encoding/binary"

// Class bodies, regions and deep nesting.
//
// Class bodies are read and written by nested calls, so a recursive type would use stack in proportion to the
// depth of its data. As in .NET, the reader and the writer count the open class bodies: a body that would open
// below InlineDepth (128) open bodies is deferred. The writer queues the object and writes nothing for its body
// yet; the reader, which counts the same way, creates the instance, stores it and queues it. Queued bodies are
// read and written later from a shallow point, so the bytes are exactly .NET's and the depth of the calls stays
// bounded whatever the data:
//
//   - outside any region: after the top-level object, once every body around it has closed, in order;
//   - inside a region (a version-tolerant body, a keyed body or member): in a section at the end of the outermost
//     region, `{int32 key, int32 length, body}*` then the section's offset, the region's length with its top bit
//     set; the key is where the deferral happened, relative to the region's start.
//
// Types that .NET builds through their constructor or compares by value (records, init-only members...) are never
// deferred: past 128 they nest in place, and past MaxDepth (512) reading or writing fails.

// Class describes the body of a [NinoType] class (its members, without the presence byte or type id in front):
// generated code declares one per class and reads and writes the class through [ReadClass] and [WriteClass], which
// count the depth and defer the body when needed.
type Class[T any] struct {
	// Read reads the members into v.
	Read func(r *Reader, v *T)
	// Write writes the members of v.
	Write func(w *Writer, v *T)
	// Deferrable is false for types .NET never defers (built by their constructor, or compared by value): it must
	// match the .NET type for the bytes to match.
	Deferrable bool
}

// body is a Class with its type erased, for the queues of deferred bodies.
type body interface {
	readAny(r *Reader, v any)
	writeAny(w *Writer, v any)
}

func (c *Class[T]) readAny(r *Reader, v any) {
	if p, ok := v.(*T); ok && p != nil {
		c.Read(r, p)
	}
}

func (c *Class[T]) writeAny(w *Writer, v any) {
	if p, ok := v.(*T); ok && p != nil {
		c.Write(w, p)
	}
}

// ReadClass reads the body of a class into a new instance and returns it (never nil): in place, or, as deep as
// .NET defers it, later (the instance is returned now and filled when its body is read).
func ReadClass[T any](r *Reader, c *Class[T]) *T {
	v := new(T)
	if d, ok := r.EnterBody(); ok {
		c.Read(r, v)
		r.ExitBody(d)
	} else {
		r.readDeep(v, c, c.Deferrable)
	}
	return v
}

// ReadClassInto is [ReadClass] into an instance the caller created (a subtype's dispatch, a type whose instance
// must exist before its body is read).
func ReadClassInto[T any](r *Reader, v *T, c *Class[T]) {
	if v == nil {
		r.Fail(CodeInvalidValue, "nil instance")
		return
	}
	if d, ok := r.EnterBody(); ok {
		c.Read(r, v)
		r.ExitBody(d)
	} else {
		r.readDeep(v, c, c.Deferrable)
	}
}

// WriteClass writes the body of v (not nil: the caller wrote its presence byte or type id), in place or, as deep as
// .NET defers it, later.
func WriteClass[T any](w *Writer, v *T, c *Class[T]) {
	if v == nil {
		w.Fail(CodeInvalidValue, "nil body")
		return
	}
	if d, ok := w.EnterBody(); ok {
		c.Write(w, v)
		w.ExitBody(d)
	} else {
		w.writeDeep(v, c, c.Deferrable)
	}
}

// EnterBody opens the body of a class that the caller reads in place, calling the code of its members directly
// (generated code does, instead of going through [ReadClass] and its [Class]): it returns the depth to give
// [Reader.ExitBody] once the members are read. ok is false from [InlineDepth] open bodies on: the caller then reads
// the body through [ReadClassInto], which defers it or nests it up to [MaxDepth] exactly as .NET does.
func (r *Reader) EnterBody() (depth int32, ok bool) {
	depth = r.depth
	if depth >= InlineDepth {
		return depth, false
	}
	r.depth = depth + 1
	return depth, true
}

// ExitBody closes a body opened by [Reader.EnterBody], which returned depth; once every body is closed, it reads
// the bodies deferred outside regions.
func (r *Reader) ExitBody(depth int32) {
	r.depth = depth
	if depth == 0 && r.ctx != nil { // The call tests whether a body waits: here that is past what Go inlines.
		r.readTopDeferred()
	}
}

// BelowInlineDepth is [Reader.EnterBody] for a body that can hold nothing that checks the depth (a class, an `object`,
// a type parameter, a counted struct, a collection of itself): nothing would see it counted, so it is only checked, and
// there is no [Reader.ExitBody] to call.
func (r *Reader) BelowInlineDepth() bool { return r.depth < InlineDepth }

// EnterBody is [Reader.EnterBody] for the writer: ok is false from [InlineDepth] open bodies on, where the caller
// writes the body through [WriteClass].
func (w *Writer) EnterBody() (depth int32, ok bool) {
	depth = w.depth
	if depth >= InlineDepth {
		return depth, false
	}
	w.depth = depth + 1
	return depth, true
}

// ExitBody closes a body opened by [Writer.EnterBody], which returned depth; once every body is closed, it writes the
// bodies deferred outside regions.
func (w *Writer) ExitBody(depth int32) {
	w.depth = depth
	if depth == 0 && w.ctx != nil {
		w.writeTopDeferred()
	}
}

// BelowInlineDepth is [Reader.BelowInlineDepth] for the writer.
func (w *Writer) BelowInlineDepth() bool { return w.depth < InlineDepth }

// deferredItem is a body read or written later.
type deferredItem struct {
	value any
	body  body
	// Where the deferral happened: keys the entry when the item is in a region's section.
	pos int
	// Writer only, to find cycles.
	anchor any
	gen    int
}

type queue struct {
	items []deferredItem
	head  int
}

func (q *queue) empty() bool { return q.head == len(q.items) }

func (q *queue) add(item deferredItem) { q.items = append(q.items, item) }

func (q *queue) next() deferredItem {
	item := q.items[q.head]
	q.head++
	return item
}

// clear empties the queue, dropping its references; a large one is not kept.
func (q *queue) clear() {
	if cap(q.items) > 1<<16 {
		q.items = nil
	} else {
		clear(q.items)
		q.items = q.items[:0]
	}
	q.head = 0
}

type readContext struct {
	top, region queue
	topActive   bool
	// The objects of tracked types read so far, in order (refs.go).
	refs []any
}

func (c *readContext) reset() {
	c.top.clear()
	c.region.clear()
	c.topActive = false
	if c.refs != nil {
		clear(c.refs)
		c.refs = c.refs[:0]
	}
}

func (r *Reader) context() *readContext {
	if r.ctx == nil {
		r.ctx = &readContext{}
	}
	return r.ctx
}

//go:noinline
func (r *Reader) readDeep(v any, b body, deferrable bool) {
	if deferrable {
		ctx := r.context()
		item := deferredItem{value: v, body: b, pos: r.Pos()}
		if r.regions == 0 {
			ctx.top.add(item)
		} else {
			ctx.region.add(item)
		}
		return
	}
	d := r.depth
	if d+r.structs >= MaxDepth {
		r.stop(errDeep)
		return
	}
	r.depth = d + 1
	b.readAny(r, v)
	r.ExitBody(d)
}

// readTopDeferred reads the bodies deferred outside regions, if there are any.
//
//go:noinline
func (r *Reader) readTopDeferred() {
	ctx := r.ctx
	if ctx.topActive || ctx.top.empty() {
		return
	}
	ctx.topActive = true
	for !ctx.top.empty() && r.err == nil {
		item := ctx.top.next()
		r.depth = 1
		item.body.readAny(r, item.value)
	}
	r.depth = 0
	ctx.top.clear()
	ctx.topActive = false
}

// EnterStruct opens the body of a struct that can hold itself (through a collection, a nullable, an interface or a
// class), or of a collection that holds itself: it is counted here with the open class bodies, up to MaxDepth. It
// returns false (and the reader has failed) past that. Call [Reader.ExitStruct] after the body.
func (r *Reader) EnterStruct() bool {
	r.structs++
	if r.structs+r.depth > MaxDepth {
		r.stop(errDeep)
		return false
	}
	return true
}

// ExitStruct closes a body opened by [Reader.EnterStruct].
func (r *Reader) ExitStruct() { r.structs-- }

// EnterSelfCollection opens a level of a collection that holds itself (type Tree []Tree), which counts as a struct's
// body does. A null or an empty one ends here: it returns its length, -1 or 0, which is all of it and is read; it is
// checked against the limit, not counted, since nothing nests in it. Otherwise it returns 1: read the collection, its
// length first, then call [Reader.ExitStruct]. Past the limit the reader has failed, and it returns -1.
func (r *Reader) EnterSelfCollection() int32 {
	if r.structs+r.depth >= MaxDepth {
		r.stop(errDeep)
		return NullLength
	}
	if b := r.buf; len(b) >= 4 {
		if n := int32(binary.LittleEndian.Uint32(b)); n == 0 || n == NullLength {
			r.buf = b[4:]
			return n
		}
	}
	r.structs++
	return 1
}

type writeContext struct {
	top, region queue
	topActive   bool
	// The deferred object whose body is being written, for cycle detection.
	current, currentAnchor any
	currentGen             int
	// The number of each object of a tracked type written so far (refs.go).
	refs map[any]int32
}

func (c *writeContext) reset() {
	c.top.clear()
	c.region.clear()
	c.topActive = false
	c.current, c.currentAnchor, c.currentGen = nil, nil, 0
	clear(c.refs)
}

func (w *Writer) context() *writeContext {
	if w.ctx == nil {
		w.ctx = &writeContext{}
	}
	return w.ctx
}

// EnterStruct is [Reader.EnterStruct] for the writer: it fails (CodeTooDeep) past MaxDepth open bodies, where a
// reader would fail too.
func (w *Writer) EnterStruct() bool {
	w.structs++
	if w.structs+w.depth > MaxDepth {
		w.failTooDeep()
		return false
	}
	return true
}

// failTooDeep fails the writer with CodeTooDeep: MaxDepth bodies are open and the next cannot be deferred.
//
//go:noinline
func (w *Writer) failTooDeep() { w.Fail(CodeTooDeep, errDeep.Detail) }

// ExitStruct closes a body opened by [Writer.EnterStruct].
func (w *Writer) ExitStruct() { w.structs-- }

// writeDeep defers a body nested too deep, or (if it cannot be) writes it in place up to MaxDepth.
//
//go:noinline
func (w *Writer) writeDeep(v any, b body, deferrable bool) {
	if deferrable {
		w.deferBody(v, b)
		return
	}
	d := w.depth
	if d+w.structs >= MaxDepth {
		w.failTooDeep()
		return
	}
	w.depth = d + 1
	b.writeAny(w, v)
	w.ExitBody(d)
}

// deferBody queues the body of v. It fails on a cycle: the deferred objects form chains (each deferred while
// writing the previous one), and an object that comes back in its own chain would be written forever. The check
// compares it with the chain's object at the last power-of-two length (Brent), as .NET does.
func (w *Writer) deferBody(v any, b body) {
	ctx := w.context()
	gen := ctx.currentGen
	anchor := ctx.currentAnchor
	if gen != 0 && gen&(gen-1) == 0 {
		anchor = ctx.current
	}
	if v == ctx.current || v == anchor {
		w.Fail(CodeCycle, "an object contains itself")
		return
	}
	item := deferredItem{value: v, body: b, pos: len(w.buf), anchor: anchor, gen: gen + 1}
	if w.regions == 0 {
		ctx.top.add(item)
	} else {
		ctx.region.add(item)
	}
}

func (w *Writer) writeDeferred(item deferredItem, depth int32) {
	ctx := w.ctx
	ctx.current, ctx.currentAnchor, ctx.currentGen = item.value, item.anchor, item.gen
	w.depth = depth
	item.body.writeAny(w, item.value)
}

// writeTopDeferred is [Reader.readTopDeferred] for the writer.
//
//go:noinline
func (w *Writer) writeTopDeferred() {
	ctx := w.ctx
	if ctx.topActive || ctx.top.empty() {
		return
	}
	ctx.topActive = true
	for !ctx.top.empty() && w.err == nil {
		w.writeDeferred(ctx.top.next(), 1)
	}
	w.depth = 0
	ctx.top.clear()
	ctx.topActive = false
	ctx.current, ctx.currentAnchor, ctx.currentGen = nil, nil, 0
}

// ReadSealed reads a sealed class: its presence byte, then (when present) its body. nil for null.
func ReadSealed[T any](r *Reader, c *Class[T]) *T {
	if !r.Present() {
		return nil
	}
	return ReadClass(r, c)
}

// WriteSealed writes a sealed class: its presence byte, then (unless v is nil) its body.
func WriteSealed[T any](w *Writer, v *T, c *Class[T]) {
	if v == nil {
		w.U8(0)
		return
	}
	w.U8(1)
	WriteClass(w, v, c)
}
