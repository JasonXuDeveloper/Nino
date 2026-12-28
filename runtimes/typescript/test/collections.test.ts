// Arrays, sets, maps, nullables, byte arrays, the type id registry, `serialize`'s shared buffers, and `serializeInto`
// into a reused writer or a caller's array.
import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { deserialize, NinoError, NinoReader, NinoSubtypes, NinoWriter, serialize, serializeInto, type NinoCodec } from "../src/nino.ts";
import { chain, ChainCodec, hex, int32, toHex, strHeader, values } from "./codecs.ts";

const i32: NinoCodec<number> = { read: (r) => r.i32(), write: (w, v) => w.i32(v) };
const text: NinoCodec<string | null> = { read: (r) => r.string(), write: (w, v) => w.string(v) };

function write(f: (w: NinoWriter) => void): Uint8Array {
  const w = new NinoWriter();
  f(w);
  return w.toBytes();
}

describe("collections", () => {
  it("writes and reads arrays, null and empty ones", () => {
    const values = [1, -2, 2147483647];
    assert.equal(toHex(write((w) => w.array(values, i32.write))), "03000000 01000000 feffffff ffffff7f".replace(/ /g, ""));
    assert.deepEqual(new NinoReader(write((w) => w.array(values, i32.write))).array(i32.read), values);
    assert.equal(toHex(write((w) => w.array(null, i32.write))), "ffffffff");
    assert.equal(new NinoReader(hex("ffffffff")).array(i32.read), null);
    assert.deepEqual(new NinoReader(hex("00000000")).array(i32.read), []);
  });

  it("writes and reads sets in their order", () => {
    const set = new Set([3, 1, 2]);
    assert.deepEqual([...new NinoReader(write((w) => w.set(set, i32.write))).set(i32.read)!], [3, 1, 2]);
    assert.equal(new NinoReader(hex("ffffffff")).set(i32.read), null);
  });

  it("writes and reads maps, null keys and values included", () => {
    const map = new Map<string | null, string | null>([["a", "x"], [null, "n"], ["名字", null]]);
    const bytes = write((w) => w.map(map, text.write, text.write));
    assert.deepEqual([...new NinoReader(bytes).map(text.read, text.read)!], [...map]);
    assert.equal(new NinoReader(hex("ffffffff")).map(text.read, text.read), null);
  });

  it("reads keys like __proto__ as Map entries, touching no prototype", () => {
    const keys = ["__proto__", "constructor", "prototype", "toString", "hasOwnProperty"];
    const map = new Map(keys.map((k, i) => [k, i] as [string, number]));
    const read = new NinoReader(write((w) => w.map(map, text.write, i32.write))).map(text.read, i32.read)!;
    assert.ok(read instanceof Map);
    assert.deepEqual([...read], [...map]);
    assert.equal(Object.getPrototypeOf(read), Map.prototype);
    assert.deepEqual(Object.keys(read), []);
    const plain = {} as Record<string, unknown>;
    assert.equal(plain.polluted, undefined);
    assert.equal(typeof plain.toString, "function");
    assert.equal(Object.getPrototypeOf(plain), Object.prototype);
  });

  it("rejects a key or element read twice, as .NET's dictionaries and sets do", () => {
    const latin1 = (t: string) => [...strHeader(2 * t.length + 1), ...[...t].map((c) => c.charCodeAt(0))];
    const utf16 = (t: string) => [...strHeader(2 * t.length), ...[...t].flatMap((c) => [c.charCodeAt(0), 0])];
    const f64 = (x: number) => [...new Uint8Array(Float64Array.of(x).buffer)];
    const cases: [string, number[], (r: NinoReader) => unknown][] = [
      ["int keys", [...int32(2), ...int32(1), ...int32(5), ...int32(1), ...int32(6)], (r) => r.map(i32.read, i32.read)],
      ["string keys", [...int32(2), ...latin1("a"), ...int32(5), ...latin1("a"), ...int32(6)],
        (r) => r.map(text.read, i32.read)],
      ["one key in Latin-1 and in UTF-16", [...int32(2), ...latin1("a"), ...int32(5), ...utf16("a"), ...int32(6)],
        (r) => r.map(text.read, i32.read)],
      ["null keys", [...int32(2), 0, ...int32(5), 0, ...int32(6)], (r) => r.map(text.read, i32.read)],
      ["int elements", [...int32(3), ...int32(7), ...int32(8), ...int32(7)], (r) => r.set(i32.read)],
      ["empty strings", [...int32(2), 1, 1], (r) => r.set(text.read)],
      ["null strings", [...int32(2), 0, 0], (r) => r.set(text.read)],
      ["NaN", [...int32(2), ...f64(NaN), ...f64(NaN)], (r) => r.set((r) => r.f64())],
    ];
    for (const [name, bytes, read] of cases)
      assert.throws(() => read(new NinoReader(Uint8Array.from(bytes))), /repeated in a map or set/, name);
    // Distinct keys are kept, however alike.
    assert.equal(new NinoReader(Uint8Array.from([...int32(2), ...latin1("a"), ...latin1("A")])).set(text.read)!.size, 2);
  });

  it("writes and reads nullable values with a presence byte", () => {
    assert.equal(toHex(write((w) => w.nullable(5, i32.write))), "0105000000");
    assert.equal(toHex(write((w) => w.nullable(null, i32.write))), "00");
    assert.equal(new NinoReader(hex("0105000000")).nullable(i32.read), 5);
    assert.equal(new NinoReader(hex("00")).nullable(i32.read), null);
    for (const bad of ["02", "ff"]) assert.throws(() => new NinoReader(hex(bad)).nullable(i32.read), NinoError);
  });

  it("copies byte arrays, also from a Node Buffer", () => {
    const data = Buffer.from(write((w) => w.bytes(Uint8Array.of(0, 1, 254, 255))));
    const bytes = new NinoReader(data).bytes()!;
    assert.equal(Object.getPrototypeOf(bytes), Uint8Array.prototype);
    assert.deepEqual([...bytes], [0, 1, 254, 255]);
    data.fill(9);
    assert.deepEqual([...bytes], [0, 1, 254, 255]);
    assert.equal(new NinoReader(hex("ffffffff")).bytes(), null);
  });

  it("writes typed arrays as their elements little-endian, and reads them back as copies", () => {
    assert.equal(toHex(write((w) => w.numbers(Int32Array.of(1, -2)))), "02000000 01000000 feffffff".replace(/ /g, ""));
    assert.equal(toHex(write((w) => w.numbers(Float32Array.of(1.5)))), "01000000 0000c03f".replace(/ /g, ""));
    assert.equal(toHex(write((w) => w.numbers(BigUint64Array.of(258n)))), "01000000 0201000000000000".replace(/ /g, ""));
    assert.equal(toHex(write((w) => w.numbers(null))), "ffffffff");
    assert.equal(new NinoReader(hex("ffffffff")).numbers(Int16Array), null);
    const types = [Int8Array, Uint8Array, Int16Array, Uint16Array, Int32Array, Uint32Array, BigInt64Array,
      BigUint64Array, Float32Array, Float64Array] as const;
    // Empty, on-heap (up to 64 bytes), in the shared buffer and in their own; at every offset of the data.
    for (const type of types)
      for (const length of [0, 3, 40, 900, 3000]) {
        const big = type === BigInt64Array || type === BigUint64Array;
        const values = new (type as new (n: number) => Int32Array)(length) as unknown as Int32Array;
        for (let i = 0; i < length; i++) (values as unknown as unknown[])[i] = big ? BigInt(i * 977 - 5000) : i * 7.25 - 900;
        const bytes = write((w) => w.numbers(values));
        // The length, then the elements' bytes (this host is little-endian).
        assert.deepEqual(bytes, Uint8Array.from([...int32(length), ...new Uint8Array(values.buffer)]));
        for (const shift of [0, 1, 3]) {
          const data = new Uint8Array(shift + bytes.length);
          data.set(bytes, shift);
          const reader = new NinoReader(data.subarray(shift));
          const read = reader.numbers(type as never) as unknown as Int32Array;
          assert.equal(Object.getPrototypeOf(read), type.prototype, `${type.name} ${length} +${shift}`);
          assert.deepEqual([...read], [...values], `${type.name} ${length} +${shift}`);
          assert.equal(reader.pos, bytes.length);
          data.fill(9);
          assert.deepEqual([...read], [...values], `${type.name} ${length} +${shift}: a copy`);
        }
      }
  });

  it("copies a block of numbers at an offset, into and out of a part of a buffer", () => {
    const part = Int16Array.from({ length: 50 }, (_, i) => 7 * i - 100).subarray(5, 45);
    const bytes = write((w) => {
      const at = w.reserve(3 + part.byteLength);
      w.view.setUint8(at, 1);
      w.numbersAt(at + 3, part);
    });
    assert.deepEqual([...bytes.subarray(3)], [...new Uint8Array(part.slice().buffer)]);
    const reader = new NinoReader(bytes), around = new Int16Array(42).fill(-1);
    reader.numbersAt(reader.take(bytes.length) + 3, around.subarray(1, 41));
    assert.deepEqual([...around], [-1, ...part, -1]);
  });

  it("reads typed arrays that share a buffer without overlapping, also from a Node Buffer", () => {
    const one = Float64Array.from({ length: 100 }, (_, i) => i / 3), two = Int16Array.from({ length: 99 }, (_, i) => -i);
    const data = Buffer.from(write((w) => {
      w.numbers(one);
      w.numbers(two);
    }));
    const reader = new NinoReader(data);
    const a = reader.numbers(Float64Array)!, b = reader.numbers(Int16Array)!;
    b.fill(1);
    assert.deepEqual(a, one);
    a.fill(2);
    assert.deepEqual([...b], new Array(99).fill(1));
  });
});

describe("registry", () => {
  class Dog {
    name: string | null = null;
  }
  class Cat {
    lives = 0;
  }
  class Stray {}
  const types = new NinoSubtypes();
  types.add(10, Dog, (r) => Object.assign(new Dog(), { name: r.string() }), (w, v) => w.string(v.name));
  types.add(-20, Cat, (r) => Object.assign(new Cat(), { lives: r.i32() }), (w, v) => w.i32(v.lives));

  it("writes the type id of the value's class, then its body", () => {
    const cat = Object.assign(new Cat(), { lives: 9 });
    assert.equal(toHex(serialize(types.codec([10, -20]), cat)), "ecffffff09000000");
    assert.deepEqual(deserialize(types.codec([10, -20]), hex("ecffffff09000000")), cat);
    assert.equal(toHex(serialize(types.codec([10]), null)), "00000000");
    assert.equal(deserialize(types.codec([10]), hex("00000000")), null);
  });

  it("reads only the ids it is given, and writes only registered classes", () => {
    assert.throws(() => deserialize(types.codec([10]), hex("ecffffff09000000")), NinoError);
    assert.throws(() => deserialize(types.codec([10, -20]), hex("0b000000")), NinoError);
    assert.throws(() => serialize(types.codec([10]), new Cat()), NinoError);
    assert.throws(() => serialize(types.codec([10, -20]), new Stray()), NinoError);
    assert.throws(() => serialize(types.codec([10, -20]), { lives: 1 }), NinoError);
  });
});

describe("serialize", () => {
  it("returns results that later ones never overwrite, 8-byte aligned", () => {
    const results = Array.from({ length: 5000 }, (_, i) => serialize(text, "value " + i));
    results.forEach((bytes, i) => {
      assert.equal(new NinoReader(bytes).string(), "value " + i);
      assert.equal(bytes.byteOffset % 8, 0);
    });
  });

  it("writes values larger than its buffers, and grows a writer keeping what it wrote", () => {
    const big = Array.from({ length: 100000 }, (_, i) => i);
    const codec: NinoCodec<number[]> = { read: (r) => r.array(i32.read)!, write: (w, v) => w.array(v, i32.write) };
    assert.deepEqual(deserialize(codec, serialize(codec, big)), big);
    assert.equal(serialize(text, "after").length, 6);
  });

  it("keeps every result intact across values of changing sizes", () => {
    const codec: NinoCodec<number[]> = { read: (r) => r.array(i32.read)!, write: (w, v) => w.array(v, i32.write) };
    const sizes = [1, 5000, 3, 70000, 20000, 2, 300000, 1, 20000, 20000, 20000, 20000, 20000, 20000, 20000, 20000, 9];
    const values = sizes.map((n, k) => Array.from({ length: n }, (_, i) => i * 31 + k));
    const results = values.map((v) => serialize(codec, v));
    results.forEach((bytes, k) => {
      assert.deepEqual(deserialize(codec, bytes), values[k]);
      assert.equal(bytes.byteOffset % 8, 0);
    });
  });

  it("reads data at any offset of any buffer", () => {
    const bytes = serialize(text, "offset");
    for (let offset = 0; offset < 9; offset++) {
      const buffer = new Uint8Array(bytes.length + offset);
      buffer.set(bytes, offset);
      assert.equal(deserialize(text, buffer.subarray(offset)), "offset");
    }
  });

  it("deserializes in a codec that deserializes, and after a value that fails to read", () => {
    // A value whose string holds another serialized value, read with deserialize while the outer call reads.
    const inner = serialize(text, "inner");
    const nested: NinoCodec<string> = {
      read: (r) => {
        const bytes = r.bytes()!;
        return deserialize(text, bytes)! + "/" + r.string();
      },
      write: (w, v) => { w.bytes(inner); w.string(v); },
    };
    assert.equal(deserialize(nested, serialize(nested, "outer")), "inner/outer");
    assert.throws(() => deserialize(text, Uint8Array.of(0xf0, 0xff, 0xff, 0xff, 0x61)), NinoError);
    assert.equal(deserialize(text, serialize(text, "after")), "after");
  });

  it("keeps working after a value that fails to write", () => {
    assert.throws(() => serialize(i32, 1n as unknown as number), TypeError);
    assert.equal(toHex(serialize(i32, 7)), "07000000");
  });
});

describe("serializeInto", () => {
  const list: NinoCodec<number[]> = { read: (r) => r.array(i32.read)!, write: (w, v) => w.array(v, i32.write) };
  // A tracked object: its reference header, then its value when new.
  const box = { n: 5 };
  const tracked: NinoCodec<{ n: number }> = {
    read: () => { throw new Error("not read"); },
    write: (w, v) => { if (w.ref(v)) w.i32(v.n); },
  };

  it("appends to a writer the bytes serialize returns, and returns their size", () => {
    const w = new NinoWriter();
    const deep = chain(300); // past 128 bodies: deferred
    assert.equal(serializeInto(text, "first", w), 6);
    const at = w.pos;
    const size = serializeInto(ChainCodec, deep, w);
    assert.equal(size, w.pos - at);
    assert.deepEqual(w.written().subarray(0, 6), serialize(text, "first"));
    assert.deepEqual(w.written().subarray(at), serialize(ChainCodec, deep));
    assert.deepEqual(values(deserialize(ChainCodec, w.written().subarray(at))), values(deep));
  });

  it("counts references per value, as each .NET call does", () => {
    const w = new NinoWriter();
    serializeInto(tracked, box, w);
    serializeInto(tracked, box, w);
    assert.equal(toHex(w.written()), "ffffffff05000000" + "ffffffff05000000");
  });

  it("reuses a reset writer's buffer: no new memory once it is large enough", () => {
    const w = new NinoWriter();
    const big = Array.from({ length: 10000 }, (_, i) => i);
    serializeInto(list, big, w);
    const buffer = w.view.buffer;
    for (let i = 0; i < 100; i++) {
      w.reset();
      assert.equal(serializeInto(list, big.slice(0, i * 100), w), 4 + 400 * i);
      assert.deepEqual(w.written(), serialize(list, big.slice(0, i * 100)));
      assert.equal(w.view.buffer, buffer);
    }
  });

  it("leaves a writer as it was when the value fails to write", () => {
    const w = new NinoWriter();
    serializeInto(i32, 7, w);
    assert.throws(() => serializeInto(i32, 1n as unknown as number, w), TypeError);
    assert.equal(toHex(w.written()), "07000000");
    serializeInto(i32, 8, w);
    assert.equal(toHex(w.written()), "0700000008000000");
  });

  it("writes into an array that fits, at any offset, and reports the size needed when it does not", () => {
    const expected = serialize(text, "array");
    for (let offset = 0; offset < 9; offset++) {
      const buffer = new Uint8Array(expected.length + offset + 3).fill(0xaa);
      const target = buffer.subarray(offset);
      assert.equal(serializeInto(text, "array", target), expected.length);
      assert.deepEqual(target.subarray(0, expected.length), expected);
      assert.equal(target[expected.length], 0xaa);
    }
    const small = new Uint8Array(3).fill(0xaa);
    assert.equal(serializeInto(text, "array", small), expected.length);
    assert.deepEqual(small, new Uint8Array(3).fill(0xaa));
    assert.equal(serializeInto(text, "array", new Uint8Array(expected.length)), expected.length);
    assert.throws(() => serializeInto(i32, 1n as unknown as number, small), TypeError);
    assert.equal(serializeInto(i32, 7, small.subarray(0, 0)), 4);
  });
});
