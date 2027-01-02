package generated

import (
	"bytes"
	"errors"
	"reflect"
	"strings"
	"testing"

	nino "github.com/JasonXuDeveloper/Nino/runtimes/go/v4"
	"github.com/JasonXuDeveloper/Nino/runtimes/go/v4/internal/corpustest"
)

// The conformance corpus over the code nino-gen generated (nino_types.go), as internal/sample runs it over
// hand-written codecs (internal/corpustest).
var corpus = corpustest.Suite{
	Codec: func(name string) (corpustest.Codec, bool) {
		c, ok := NinoCodecOf(name)
		return corpustest.FuncsInto(c.Read, c.ReadInto, c.Write), ok
	},
	Unsupported: unsupported,
	Expected:    func(v any) any { return sameGoType(topLevelUnion(v)) },
}

// topLevelUnion is the value of a union read at the top level, which Go reads as its case's value: NinoCodecOf
// returns it as `any`, which keeps no union interface (a member of a union's type renders as the union).
func topLevelUnion(v any) any {
	if m, ok := v.(map[string]any); ok {
		if _, union := m["$case"]; union {
			return m["value"]
		}
	}
	return v
}

func TestConformanceValid(t *testing.T)       { corpus.Valid(t) }
func TestConformanceMalicious(t *testing.T)   { corpus.Malicious(t) }
func TestConformanceTruncations(t *testing.T) { corpus.Truncations(t) }

// TestCorpusTypesCovered checks that every type the corpus names has a codec here or is listed as unsupported.
func TestCorpusTypesCovered(t *testing.T) { corpus.Covered(t) }

// unsupported is the reason a type cannot be read here, or "": nino-gen leaves it out of Go (NINOGEN002).
func unsupported(typeName string) string {
	if typeName == "Conformance.NestHolder" {
		return "Nest<T> holds itself with other type arguments, which Go's generics reject"
	}
	return ""
}

// goTypeOf names the closed generic types that are one Go type with another (nino-gen's NINOGEN002 warnings: "left
// out of the polymorphic slots in Go"): Wrap<int?[]>, Wrap<List<int?>> and Wrap<HashSet<int?>> are all
// Wrap[[]nino.NullableSlot[int32]], whose NinoTypeName is the first one's. Their bytes are the same; only the name differs.
var goTypeOf = map[string]string{
	"Conformance.Wrap<System.Nullable<System.Int32>[]>":                                "Conformance.Wrap<System.Collections.Generic.HashSet<System.Nullable<System.Int32>>>",
	"Conformance.Wrap<System.Collections.Generic.List<System.Nullable<System.Int32>>>": "Conformance.Wrap<System.Collections.Generic.HashSet<System.Nullable<System.Int32>>>",
}

// sameGoType replaces, in an expected value, the .NET names of goTypeOf with the name Go gives their type.
func sameGoType(v any) any {
	switch v := v.(type) {
	case map[string]any:
		for k, x := range v {
			if name, ok := x.(string); ok && k == "$type" && goTypeOf[name] != "" {
				v[k] = goTypeOf[name]
				continue
			}
			v[k] = sameGoType(x)
		}
	case []any:
		for i, x := range v {
			v[i] = sameGoType(x)
		}
	}
	return v
}

// tagsRefuse are the valid cases struct tags cannot read, because of their type or of one behind a type id, by a part
// of the reason given.
var tagsRefuse = map[string][]string{
	"does not write tuple(":                {"structs-default", "structs-values", "structs-empty-collections"},
	"48 bytes, the Go type takes 56":       {"bcl-raw-default", "bcl-raw-values"}, // its tuples as Go lays them out
	"HoldsNullables does not write raw(":   {"bcl-raw-nullables"},
	"dateTime at 8, the Go type has it at": {"bcl-raw-offset"},
	"the encoding grid is not supported": {
		"collections-null", "collections-empty", "collections-values", "collections-set-null", "collections-large",
		"nullable-sequences", "nullable-sequences-empty",
	},
	"[NinoType] collections":          {"nino-collections", "nino-collections-null"},
	"reference tracking":              {"references-forms", "references-deep-cycle", "references-deep-tolerant"},
	"a C# union is not supported":     {"unions-values", "unions-empty"},
	"type not allowed here: type id ": {"polymorphism", "polymorphism-generic-root", "generic-slots", "references-shared"},
}

// ownName is the .NET name of the generated type of v, or "".
func ownName(v any) string {
	t := reflect.TypeOf(v)
	if t != nil && t.Kind() == reflect.Pointer {
		t = t.Elem()
	}
	if t == nil || !t.Implements(reflect.TypeFor[interface{ NinoTypeName() string }]()) {
		return ""
	}
	return reflect.Zero(t).Interface().(interface{ NinoTypeName() string }).NinoTypeName()
}

// polymorphicRoot holds the value of a base type's case: behind its type id, as a member of that type is.
type polymorphicRoot struct{ Value nino.Typed }

// TestStructTags runs the valid cases through the struct tags of the generated types, those a polymorphic slot may
// hold registered by NinoRegisterTypes: tags read and write what the generated code does, or say why they cannot
// (tagsRefuse), never anything else.
func TestStructTags(t *testing.T) {
	var refused *nino.TagError
	if err := NinoRegisterTypes(); !errors.As(err, &refused) {
		t.Fatalf("NinoRegisterTypes: %v, want the types tags cannot map", err)
	}
	reasons := map[string]string{}
	for reason, cases := range tagsRefuse {
		for _, name := range cases {
			reasons[t.Name()+"/"+name] = reason
		}
	}
	tags := corpus
	tags.Check = func(t *testing.T, name string, data []byte, v any) {
		generated, _ := corpus.Codec(name)
		want, err := generated.Write(v)
		if err != nil {
			t.Fatal(err)
		}
		if ownName(v) != name {
			typed, ok := v.(nino.Typed)
			if v != nil && !ok {
				t.Skip("a union's case")
			}
			v = polymorphicRoot{typed}
		}
		p := reflect.New(reflect.TypeOf(v))
		err = nino.UnmarshalExact(data, p.Interface())
		if reason := reasons[t.Name()]; reason != "" {
			if !errors.As(err, &refused) && !errors.Is(err, nino.ErrUnknownType) || !strings.Contains(err.Error(), reason) {
				t.Fatalf("tags: %v, want %q", err, reason)
			}
			t.Skip(err)
		}
		if err != nil {
			t.Fatalf("tags: %v", err)
		}
		got := p.Elem().Interface()
		if g, w := corpustest.Render(got), corpustest.Render(v); !reflect.DeepEqual(g, w) {
			t.Fatalf("tags read %.2000v\nwant %.2000v", g, w)
		}
		if out, err := nino.MarshalAppend(corpustest.Dirty(), got); err != nil || !bytes.Equal(out, want) {
			t.Fatalf("tags wrote %.400x (%v)\nwant %.400x", out, err, want)
		}
	}
	tags.Valid(t)
}
