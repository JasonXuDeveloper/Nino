package nino

import (
	"bytes"
	"math/rand"
	"strconv"
	"strings"
	"testing"
	"unicode/utf8"
	"unsafe"
)

// The vector path for writing strings (where the platform has one) against the Go loops, byte for byte.

// wireChars are chars of every length and kind the vector path tells apart, and bytes that are not UTF-8.
var wireChars = []string{
	"a", "z", "\x00", "\x7f", // ASCII
	"\u0080", "é", "ÿ", // Latin-1 (C2, C3)
	"Ā", "Ж", "߿", // 2 bytes above U+00FF
	"ࠀ", "字", "퟿", "", "￿", // 3 bytes
	"\xed\xa0\x80", "\xed\xbf\xbf", "\xed\xb0\x80", // surrogates (WTF-8)
	"🎉", "\U00010000", "\U0010ffff", // 4 bytes
	"\x80", "\xbf", "\xc0\x80", "\xc1\xbf", "\xc0", "\xc1", "\xc2", "\xe0\x80\x80", "\xe0\x9f\xbf", "\xe4\xb8", "\xf0\x8f\xbf\xbf",
	"\xf4\x90\x80\x80", "\xf5\x80\x80\x80", "\xff", "\xf0\x9f\x8e", // not UTF-8
}

// setWire takes the Go loops (tier 0) or a vector path of the writer; resetWire takes the one the processor takes.
func setWire(tier int) { setWriteTier(tier) }

func resetWire() { setWriteTier(best(writeTiers)) }

func wireTiers() []int { return writeTiers }

// writeBoth writes s after a prefix of pad bytes with each vector path and without, into buffers of size bytes or
// more, and fails when the bytes differ, or those of the vector path called for all of s, however short it is, or when
// a byte behind the buffer changes.
func writeBoth(t *testing.T, s string, pad, size int) {
	t.Helper()
	defer resetWire()
	write := func(tier int) []byte {
		t.Helper()
		setWire(tier)
		array := bytes.Repeat([]byte{0xA5}, size+2*wireSlack)
		w := &Writer{buf: array[:0:size]}
		for range pad {
			w.U8(0xAB)
		}
		w.String(s)
		if bytes.Count(array[size:], []byte{0xA5}) != 2*wireSlack {
			t.Fatalf("%q (%s, after %d bytes): stored past the buffer of %d", s, tierName(tier), pad, size)
		}
		return w.Bytes()
	}
	want := write(0)
	for _, tier := range wireTiers() {
		if s != "" {
			// Valid text is never left to the Go loops, and no text makes it store past the room it is given.
			setWire(tier)
			room := 2*len(s) + wireSlack
			dst := bytes.Repeat([]byte{0xA5}, room+2*wireSlack)
			r := wireString(unsafe.Pointer(unsafe.SliceData(dst)), 0, unsafe.Pointer(unsafe.StringData(s)), len(s))
			if r == wireInvalid && utf8.ValidString(s) {
				t.Fatalf("%q (%s): the vector path took valid text as invalid", s, tierName(tier))
			}
			if bytes.Count(dst[room:], []byte{0xA5}) != 2*wireSlack {
				t.Fatalf("%q (%s): the vector path stored past its room of %d bytes", s, tierName(tier), room)
			}
			if r != wireInvalid {
				size, v := r, 2*r+1
				if r < 0 {
					size, v = 2*^r, 2*^r
				}
				got := append(make([]byte, headerSize(uint32(v))), dst[:size]...)
				putHeader(got, uint32(v))
				if !bytes.Equal(got, want[pad:]) {
					t.Fatalf("%q (%s): the vector path wrote\n% X\nwant\n% X", s, tierName(tier), got, want[pad:])
				}
			}
		}
		if got := write(tier); !bytes.Equal(got, want) {
			t.Fatalf("%q (%s, after %d bytes, buffer of %d): wrote\n% X\nwant\n% X", s, tierName(tier), pad, size, got, want)
		}
	}
}

// writeStringsBoth writes strs with each vector path and without, and fails when the bytes differ.
func writeStringsBoth(t *testing.T, strs []string) {
	t.Helper()
	defer resetWire()
	setWire(0)
	ref := NewWriter(0)
	WriteStrings(ref, strs)
	for _, tier := range wireTiers() {
		setWire(tier)
		w := NewWriter(0)
		WriteStrings(w, strs)
		if string(w.Bytes()) != string(ref.Bytes()) {
			t.Fatalf("%q (%s): WriteStrings wrote\n% X\nwant\n% X", strs[0], tierName(tier), w.Bytes(), ref.Bytes())
		}
	}
}

func TestWireStringBlocks(t *testing.T) {
	if !hasWire {
		t.Skip("no vector path here")
	}
	rnd := rand.New(rand.NewSource(1))
	// Every length up to 256 of each kind with others among it at random, and ASCII with one char at each position. The
	// others are Latin-1 alone, then chars of every length, then all: a long text with bytes that are not UTF-8 is the
	// loops' to write, whatever part of it the vector path is given.
	for n := 0; n <= 256; n++ {
		for _, a := range wireChars {
			for _, others := range [][]string{wireChars[:7], wireChars[:21], wireChars, wireChars, wireChars} {
				var sb strings.Builder
				for sb.Len() < n {
					if rnd.Intn(3) == 0 {
						sb.WriteString(others[rnd.Intn(len(others))])
					} else {
						sb.WriteString(a)
					}
				}
				s := sb.String()
				writeBoth(t, s, rnd.Intn(5), 0)
				writeBoth(t, s, 0, 4+2*len(s)+wireSlack)
				// Buffers the vector path has room in for a part of the text: it takes only a long one (wirePart).
				for _, s := range []string{s, s + s + s} {
					writeBoth(t, s, 0, rnd.Intn(4+2*len(s)+wireSlack))
				}
			}
		}
	}
	ascii := strings.Repeat("The quick brown fox jumps over. ", 9)
	for _, c := range wireChars {
		for at := 0; at <= len(ascii); at++ {
			writeBoth(t, ascii[:at]+c+ascii[at:], 0, 0)
		}
	}
}

// TestWireStringRuns writes text of 2-byte chars alone (Cyrillic, Greek, Hebrew, Arabic) and of 3-byte chars alone
// (Chinese, Japanese, Thai), which a vector path may take in steps of its own, checks and all: runs of every length
// before and after other text, with a char of every kind at each position, and with every value in each byte of a char.
func TestWireStringRuns(t *testing.T) {
	if !hasWire {
		t.Skip("no vector path here")
	}
	rnd := rand.New(rand.NewSource(4))
	check := func(s string) {
		t.Helper()
		writeBoth(t, s, 0, 0)
		writeBoth(t, s, 0, 4+2*len(s)+wireSlack)
		writeBoth(t, s, 0, rnd.Intn(4+2*len(s)+wireSlack))
		if len(s) < 64 {
			writeStringsBoth(t, []string{s, "a", s})
		}
	}
	other := append([]string{
		"", "ab", "abc", "éa", "Жa", "字a", "🎉a", "строка ", "crème brûlée", "日本, 日本, ", "🎉🎉🎉🎉",
	}, wireChars...)
	long := []string{"ab" + strings.Repeat("\x80", 300), "字" + strings.Repeat("The quick brown fox jumps over. ", 10)}
	for _, bases := range [][]rune{ // the first and the last chars of their length, and between
		{0x80, 'é', 0xFF, 0x100, 'Ж', 'א', 0x7FF},
		{0x800, 0x3042, '字', 0xD7FF, 0xE000, 0xFFFF},
	} {
		run := func(n int) string {
			text := make([]rune, n)
			for k := range text {
				text[k] = bases[rnd.Intn(len(bases))]
			}
			return string(text)
		}
		for n := 0; n <= 70; n++ {
			for _, c := range other {
				check(c + run(n))
				check(run(n) + c)
			}
		}
		for _, c := range wireChars {
			for at := 0; at <= 40; at++ {
				check(run(at) + c + run(40-at))
			}
		}
		size := utf8.RuneLen(bases[0])
		for _, r := range bases {
			for v := range 256 {
				for k := range size {
					for _, n := range []int{8 + rnd.Intn(8), 16 + rnd.Intn(8)} {
						text := []byte(run(n))
						at := size * rnd.Intn(n)
						copy(text[at:], string(r))
						text[at+k] = byte(v)
						check(string(text))
					}
				}
			}
		}
		long = append(long, run(150), "ab"+run(150))
	}
	// Buffers of every size: the vector path takes a part of the text, which never ends within a char, or none where
	// there is no char's start to end it at. What it wrote of the ASCII after a wide char is more than the text has
	// bytes, and all of it is kept when the buffer grows for the rest.
	for _, s := range long {
		for size := range 4 + 2*len(s) + wireSlack {
			writeBoth(t, s, 0, size)
		}
	}
}

func FuzzWireString(f *testing.F) {
	for _, c := range wireChars {
		f.Add([]byte("crème brûlée "+c), 3)
		f.Add([]byte("日本語のテキストの長い文字列、四十八バイト以上"+c+"続きの文字列"), 3)
		f.Add([]byte("длиннаястрокакириллицыбезпробелов"+c+"продолжение"), 3)
		f.Add([]byte(strings.Repeat("Съешь же ещё этих мягких французских булок. ", 4)+c+", 日本語"), 600)
	}
	f.Fuzz(func(t *testing.T, b []byte, pad int) {
		if !hasWire {
			t.Skip("no vector path here")
		}
		writeBoth(t, string(b), pad&7, 0)
		// A buffer the vector path has room in for all of the text, a part of it or none.
		writeBoth(t, string(b), 0, int(uint(pad)%uint(4+2*len(b)+wireSlack)))
		if utf8.Valid(b) {
			writeBoth(t, string(b), 0, 4+2*len(b)+64)
		}
	})
}

// TestWriteStrings writes lists of strings of every kind (empty, nil, not UTF-8, long) with WriteStrings and
// WriteStringPtrs, with the vector path and without, into buffers of several sizes, against writeSlice of each
// string.
func TestWriteStrings(t *testing.T) {
	rnd := rand.New(rand.NewSource(2))
	for round := 0; round < 300; round++ {
		count := rnd.Intn(80)
		if round == 0 {
			count = 0
		}
		strs := make([]string, count)
		ptrs := make([]*string, count)
		for k := range strs {
			var sb strings.Builder
			n := rnd.Intn(40)
			if rnd.Intn(20) == 0 {
				n = rnd.Intn(600)
			}
			base := wireChars[rnd.Intn(len(wireChars))]
			for sb.Len() < n {
				if rnd.Intn(4) == 0 {
					sb.WriteString(wireChars[rnd.Intn(len(wireChars))])
				} else {
					sb.WriteString(base)
				}
			}
			strs[k] = sb.String()
			if rnd.Intn(6) != 0 {
				ptrs[k] = &strs[k]
			}
		}
		size := []int{0, 16, 300, 1 << 16}[rnd.Intn(4)]
		check := func(name string, write func(w *Writer), want func(w *Writer)) {
			defer resetWire()
			setWire(0)
			ref := NewWriter(0)
			ref.U8(0xAB)
			want(ref)
			for _, tier := range append([]int{0}, wireTiers()...) {
				setWire(tier)
				w := NewWriter(size)
				w.U8(0xAB)
				write(w)
				if !bytes.Equal(w.Bytes(), ref.Bytes()) {
					t.Fatalf("%s (%s, %d strings, buffer %d): wrote\n% X\nwant\n% X", name, tierName(tier), count, size, w.Bytes(), ref.Bytes())
				}
			}
		}
		check("WriteStrings", func(w *Writer) { WriteStrings(w, strs) }, func(w *Writer) { writeSlice(w, strs, (*Writer).String) })
		check("WriteStringPtrs", func(w *Writer) { WriteStringPtrs(w, ptrs) }, func(w *Writer) { writeSlice(w, ptrs, (*Writer).StringPtr) })
	}
	check := func(w *Writer) []byte { return w.Bytes() }
	w := NewWriter(0)
	WriteStrings(w, nil)
	WriteStringPtrs(w, nil)
	if got := check(w); !bytes.Equal(got, []byte{0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF}) {
		t.Fatalf("nil lists: % X", got)
	}
}

// wireUnits are UTF-16 code units of every kind the reader's vector path tells apart.
var wireUnits = []uint16{0, 'a', 0x7F, 0x80, 0xE9, 0xFF, 0x100, 0x416, 0x7FF, 0x800, 0x5B57, 0xD7FF, 0xD800, 0xDBFF,
	0xDC00, 0xDFFF, 0xE000, 0xFFFD, 0xFFFF}

// readBoth converts src as UTF-16 (its even length) and as Latin-1 with each of the reader's vector paths and with
// the Go loops, and fails when the bytes differ: the whole text at once, and as [utf16Text] and [latin1Text] convert
// it into memory that ends with the text or a little after it.
func readBoth(t *testing.T, src []byte) {
	t.Helper()
	defer setReadTier(best(readTiers))
	units := len(src) / 2
	want16 := make([]byte, 3*units)
	want16 = want16[:utf16UTF8(want16, src[:2*units])]
	want1 := make([]byte, 2*len(src))
	want1 = want1[:latin1UTF8(want1, src)]
	if got := utf16Size(src[:2*units]); got != len(want16) {
		t.Fatalf("UTF-16 % X: %d bytes, want %d", src[:2*units], got, len(want16))
	}
	inParts := func(name string, want []byte, convert func(t []byte) int) {
		t.Helper()
		for _, room := range []int{0, 5, wireSlack - 1} {
			n := len(want) + room
			got := bytes.Repeat([]byte{0xA5}, n+2*wireSlack)
			if m := convert(got[:n:n]); !bytes.Equal(got[:m], want) || bytes.Count(got[n:], []byte{0xA5}) != 2*wireSlack {
				t.Fatalf("%s % X into %d bytes: wrote\n% X\nwant\n% X", name, src, n, got, want)
			}
		}
	}
	for _, tier := range readTiers {
		setReadTier(tier)
		// The room the reader gives them: 64 bytes past the most the text can take, garbage in it.
		got := bytes.Repeat([]byte{0xA5}, 3*units+64)
		got = got[:readUTF16(unsafe.Pointer(unsafe.SliceData(got)), unsafe.Pointer(unsafe.SliceData(src)), units)]
		if !bytes.Equal(got, want16) {
			t.Fatalf("UTF-16 (%s) % X: wrote\n% X\nwant\n% X", tierName(tier), src[:2*units], got, want16)
		}
		got = bytes.Repeat([]byte{0xA5}, 2*len(src)+64)
		got = got[:readLatin1(unsafe.Pointer(unsafe.SliceData(got)), unsafe.Pointer(unsafe.SliceData(src)), len(src))]
		if !bytes.Equal(got, want1) {
			t.Fatalf("Latin-1 (%s) % X: wrote\n% X\nwant\n% X", tierName(tier), src, got, want1)
		}
		inParts("UTF-16 ("+tierName(tier)+")", want16, func(t []byte) int { return utf16Text(t, src[:2*units]) })
		inParts("Latin-1 ("+tierName(tier)+")", want1, func(t []byte) int { return latin1Text(t, src) })
	}
}

// TestReadVector converts UTF-16 and Latin-1 text of every length up to 256 with each vector path and the Go
// loops: units of every kind at random, one unit of each kind at each position among ASCII, and nothing but pairs of
// surrogates (which a text converted in parts must not be cut in).
func TestReadVector(t *testing.T) {
	if !hasRead {
		t.Skip("no vector path here")
	}
	rnd := rand.New(rand.NewSource(3))
	for n := 0; n <= 256; n++ {
		for round := 0; round < 40; round++ {
			src := make([]byte, 2*n)
			base := wireUnits[rnd.Intn(len(wireUnits))]
			for k := 0; k < n; k++ {
				u := base
				if rnd.Intn(3) == 0 {
					u = wireUnits[rnd.Intn(len(wireUnits))]
				}
				if rnd.Intn(8) == 0 {
					u = uint16(rnd.Intn(0x10000))
				}
				src[2*k], src[2*k+1] = byte(u), byte(u>>8)
			}
			readBoth(t, src)
			l1 := make([]byte, n)
			for k := range l1 {
				l1[k] = byte(rnd.Intn(256))
				if rnd.Intn(2) == 0 {
					l1[k] &= 0x7F
				}
			}
			readBoth(t, l1)
		}
	}
	for _, u := range wireUnits {
		for _, next := range []uint16{'a', 0xDC00, 0xD800} {
			for at := 0; at < 40; at++ {
				src := make([]byte, 80)
				for k := 0; k < 40; k++ {
					src[2*k] = 'a' + byte(k%26)
				}
				src[2*at], src[2*at+1] = byte(u), byte(u>>8)
				if at+1 < 40 {
					src[2*at+2], src[2*at+3] = byte(next), byte(next>>8)
				}
				for n := 2 * at; n <= 80; n += 2 {
					readBoth(t, src[:n])
				}
			}
		}
	}
	for n := range 300 {
		readBoth(t, append(bytes.Repeat([]byte{'a', 0}, n%2), bytes.Repeat([]byte{0x3C, 0xD8, 0x89, 0xDF}, n)...))
	}
}

// FuzzReadVector converts any bytes as UTF-16 and as Latin-1 with each vector path and the Go loops.
func FuzzReadVector(f *testing.F) {
	f.Add([]byte("a\x00\x00\xd8\x00\xdc\xe9\x00"))
	f.Fuzz(func(t *testing.T, src []byte) {
		if !hasRead {
			t.Skip("no vector path here")
		}
		readBoth(t, src)
	})
}

// benchStrings are the bench module's mixed strings (bench/strings.go): ASCII, Latin-1 and other text in turn.
func benchStrings() []string {
	v := make([]string, 1000)
	for i := range v {
		n := strconv.Itoa(i)
		switch i % 3 {
		case 0:
			v[i] = "string " + n
		case 1:
			v[i] = "crème brûlée " + n
		default:
			v[i] = "строка 字符串 🎉 " + n
		}
	}
	return v
}

// BenchmarkStringTiers writes and reads the mixed strings with each tier of the vector paths and with the Go loops.
func BenchmarkStringTiers(b *testing.B) {
	v := benchStrings()
	w := NewWriter(1 << 16)
	WriteStrings(w, v)
	data := append([]byte(nil), w.Bytes()...)
	for _, tier := range append([]int{0}, writeTiers...) {
		b.Run("write/"+tierName(tier), func(b *testing.B) {
			defer resetWire()
			setWire(tier)
			for range b.N {
				w.Reset()
				WriteStrings(w, v)
			}
		})
	}
	for _, tier := range append([]int{0}, readTiers...) {
		b.Run("read/"+tierName(tier), func(b *testing.B) {
			defer setReadTier(best(readTiers))
			setReadTier(tier)
			for range b.N {
				r := NewReader(data)
				readSlice(r, 1, (*Reader).String)
			}
		})
	}
}
