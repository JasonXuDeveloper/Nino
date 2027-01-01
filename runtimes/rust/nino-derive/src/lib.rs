//! `#[derive(NinoRead, NinoWrite)]`: the codecs Nino's generator writes for a `[NinoType]`, from attributes on a
//! Rust struct or enum. The expansion is plain calls into `nino-serialization` (no reflection, nothing at run time that
//! hand-written code would not do); see `runtimes/rust/README.md` for the attributes.
//!
//! On a struct, `#[nino(...)]` takes:
//! - `format = "positional" | "version_tolerant" | "keyed"`: the .NET `NinoFormat` (`Positional`, `VersionTolerant`,
//!   `Keyed`).
//! - `kind = "class" | "open" | "struct" | "raw"`: a sealed class (presence byte), a class that is not sealed (its
//!   type id), a struct (no header) or an unmanaged struct written as raw memory in the canonical layout
//!   (`pack = n`, `size = n` as `[StructLayout]`).
//! - `id = "Namespace.Type"` or `id = 0x...`: the type id, for subtypes read behind one (polymorphic enums).
//! - `deferrable = false`: a type .NET never defers (a record, a type built through a constructor taking its members);
//!   taken from the layout's `deferrable=` when not given.
//! - `layout = "..."`: the type's published `[NinoTypeLayout]`, checked against the struct at compile time.
//! - `crate = "path"`: where the runtime is, when it is not `nino`.
//!
//! On a field: `index = n` (position in the .NET member order), `name = "CSharpName"`, `key = "Name"` and
//! `former = "OldName"` (keyed members), `utf8` (`[NinoUtf8]`), `skip`.
//!
//! On an enum (a polymorphic declared type): one variant per concrete type, each holding it (or a `Box` of it);
//! `#[nino(id = ...)]` on a variant overrides the type's own id.

use proc_macro::TokenStream;
use proc_macro2::{Span, TokenStream as Tokens};
use quote::{format_ident, quote, quote_spanned};
use syn::spanned::Spanned;
use syn::{
    parse_macro_input, Data, DeriveInput, Error, Fields, GenericArgument, GenericParam, LitInt, LitStr, PathArguments,
    Type,
};

/// `#[derive(NinoRead)]`: reading the type in Nino's wire format.
#[proc_macro_derive(NinoRead, attributes(nino))]
pub fn derive_read(input: TokenStream) -> TokenStream {
    let input = parse_macro_input!(input as DeriveInput);
    derive(input, Side::Read)
}

/// `#[derive(NinoWrite)]`: writing the type in Nino's wire format.
#[proc_macro_derive(NinoWrite, attributes(nino))]
pub fn derive_write(input: TokenStream) -> TokenStream {
    let input = parse_macro_input!(input as DeriveInput);
    derive(input, Side::Write)
}

fn derive(mut input: DeriveInput, side: Side) -> TokenStream {
    match &mut input.data {
        Data::Struct(s) => s.fields.iter_mut().for_each(|f| ungroup(&mut f.ty)),
        Data::Enum(e) => e.variants.iter_mut().flat_map(|v| &mut v.fields).for_each(|f| ungroup(&mut f.ty)),
        Data::Union(_) => {}
    }
    expand(&input, side).unwrap_or_else(Error::into_compile_error).into()
}

/// Takes `ty` and the types in it out of the groups around them: a `$t:ty` of a `macro_rules!` arrives in an invisible
/// one ([`Type::Group`]), and parentheses say nothing either. Done once, before anything looks at a type: a `String`
/// left in one is no `String` to [`segment`], and a check that does not know a type passes it.
fn ungroup(ty: &mut Type) {
    while let Type::Group(syn::TypeGroup { elem, .. }) | Type::Paren(syn::TypeParen { elem, .. }) = ty {
        *ty = std::mem::replace(elem, Type::Verbatim(Tokens::new()));
    }
    match ty {
        Type::Array(a) => ungroup(&mut a.elem),
        Type::Tuple(t) => t.elems.iter_mut().for_each(ungroup),
        Type::Path(p) => {
            for seg in &mut p.path.segments {
                if let PathArguments::AngleBracketed(a) = &mut seg.arguments {
                    for arg in &mut a.args {
                        if let GenericArgument::Type(t) = arg {
                            ungroup(t);
                        }
                    }
                }
            }
        }
        _ => {}
    }
}

/// Where the code that reads or writes a member of type `ty` reports its errors: at the type, but with the names of
/// the derive's own code. A type that comes from elsewhere than the struct (an argument of the `macro_rules!` that
/// writes the struct, say) has a span in which the `self`, `r` and `w` of the method around that code do not exist.
/// Constant code names none of these and keeps the type's own span, for a shorter message.
fn at(ty: &Type) -> Span {
    ty.span().resolved_at(Span::call_site())
}

#[derive(Clone, Copy, PartialEq)]
enum Side {
    Read,
    Write,
}

#[derive(Clone, Copy, PartialEq, Debug)]
enum Format {
    Positional,
    VersionTolerant,
    Keyed,
}

#[derive(Clone, Copy, PartialEq, Debug)]
enum Kind {
    /// A sealed class: a presence byte, then the body.
    Class,
    /// A class that is not sealed: its type id (0 = null), then the body.
    Open,
    Struct,
    Raw,
}

/// The type id: a name hashed by the runtime's `type_id`, or a number.
enum Id {
    Name(LitStr),
    Value(i32),
}

struct TypeOpts {
    format: Option<(Format, Span)>,
    kind: Option<(Kind, Span)>,
    id: Option<Id>,
    deferrable: Option<(bool, Span)>,
    layout: Option<LitStr>,
    krate: Option<syn::Path>,
    pack: Option<usize>,
    size: Option<usize>,
}

struct FieldOpts {
    index: Option<(u32, Span)>,
    name: Option<String>,
    key: Option<(String, Span)>,
    former: Vec<(String, Span)>,
    utf8: Option<Span>,
    skip: bool,
}

/// A member: a field written on the wire.
struct Member<'a> {
    ident: &'a syn::Ident,
    ty: &'a Type,
    opts: FieldOpts,
    /// The .NET member name (`name`, or the field's name in PascalCase).
    cs_name: String,
}

fn type_opts(attrs: &[syn::Attribute]) -> syn::Result<TypeOpts> {
    let mut o = TypeOpts {
        format: None,
        kind: None,
        id: None,
        deferrable: None,
        layout: None,
        krate: None,
        pack: None,
        size: None,
    };
    for attr in attrs.iter().filter(|a| a.path().is_ident("nino")) {
        attr.parse_nested_meta(|meta| {
            if meta.path.is_ident("format") {
                let s: LitStr = meta.value()?.parse()?;
                let f = match s.value().as_str() {
                    "positional" => Format::Positional,
                    "version_tolerant" => Format::VersionTolerant,
                    "keyed" => Format::Keyed,
                    _ => {
                        return Err(Error::new(s.span(), "format is \"positional\", \"version_tolerant\" or \"keyed\""))
                    }
                };
                o.format = Some((f, s.span()));
            } else if meta.path.is_ident("kind") {
                let s: LitStr = meta.value()?.parse()?;
                let k = match s.value().as_str() {
                    "class" => Kind::Class,
                    "open" => Kind::Open,
                    "struct" => Kind::Struct,
                    "raw" => Kind::Raw,
                    _ => return Err(Error::new(s.span(), "kind is \"class\", \"open\", \"struct\" or \"raw\"")),
                };
                o.kind = Some((k, s.span()));
            } else if meta.path.is_ident("id") {
                o.id = Some(parse_id(&meta)?);
            } else if meta.path.is_ident("deferrable") {
                let b: syn::LitBool = meta.value()?.parse()?;
                o.deferrable = Some((b.value, b.span()));
            } else if meta.path.is_ident("layout") {
                o.layout = Some(meta.value()?.parse()?);
            } else if meta.path.is_ident("crate") {
                let s: LitStr = meta.value()?.parse()?;
                o.krate = Some(s.parse()?);
            } else if meta.path.is_ident("pack") {
                let n: LitInt = meta.value()?.parse()?;
                let v: usize = n.base10_parse()?;
                if !v.is_power_of_two() || v > 128 {
                    return Err(Error::new(n.span(), "pack is a power of two up to 128, as [StructLayout(Pack = n)]"));
                }
                o.pack = Some(v);
            } else if meta.path.is_ident("size") {
                let n: LitInt = meta.value()?.parse()?;
                o.size = Some(n.base10_parse()?);
            } else {
                return Err(meta.error(
                    "unknown nino attribute: expected format, kind, id, deferrable, layout, crate, pack or size",
                ));
            }
            Ok(())
        })?;
    }
    Ok(o)
}

fn parse_id(meta: &syn::meta::ParseNestedMeta) -> syn::Result<Id> {
    let value = meta.value()?;
    if value.peek(LitStr) {
        let s: LitStr = value.parse()?;
        if s.value().is_empty() {
            return Err(Error::new(s.span(), "a type id name is not empty"));
        }
        Ok(Id::Name(s))
    } else {
        let n: LitInt = value.parse()?;
        let v: i64 = n.base10_parse()?;
        let v = i32::try_from(v)
            .or_else(|_| u32::try_from(v).map(|u| u as i32))
            .map_err(|_| Error::new(n.span(), "a type id is a 32-bit integer"))?;
        if v == 0 {
            return Err(Error::new(n.span(), "a type id is not 0 (0 is null on the wire)"));
        }
        Ok(Id::Value(v))
    }
}

fn field_opts(field: &syn::Field) -> syn::Result<FieldOpts> {
    let mut o = FieldOpts { index: None, name: None, key: None, former: Vec::new(), utf8: None, skip: false };
    for attr in field.attrs.iter().filter(|a| a.path().is_ident("nino")) {
        attr.parse_nested_meta(|meta| {
            if meta.path.is_ident("index") {
                let n: LitInt = meta.value()?.parse()?;
                o.index = Some((n.base10_parse()?, n.span()));
            } else if meta.path.is_ident("name") {
                let s: LitStr = meta.value()?.parse()?;
                o.name = Some(s.value());
            } else if meta.path.is_ident("key") {
                let s: LitStr = meta.value()?.parse()?;
                o.key = Some((s.value(), s.span()));
            } else if meta.path.is_ident("former") {
                let s: LitStr = meta.value()?.parse()?;
                o.former.push((s.value(), s.span()));
            } else if meta.path.is_ident("utf8") {
                o.utf8 = Some(meta.path.span());
            } else if meta.path.is_ident("skip") {
                o.skip = true;
            } else {
                return Err(meta.error("unknown nino field attribute: expected index, name, key, former, utf8 or skip"));
            }
            Ok(())
        })?;
    }
    Ok(o)
}

/// FNV-1a over UTF-16 code units, low byte first; 0 becomes 1 (the runtime's `type_id`).
fn fnv(name: &str) -> i32 {
    let mut h: u32 = 0x811C_9DC5;
    for unit in name.encode_utf16() {
        h = (h ^ u32::from(unit & 0xFF)).wrapping_mul(0x0100_0193);
        h = (h ^ u32::from(unit >> 8)).wrapping_mul(0x0100_0193);
    }
    if h == 0 {
        1
    } else {
        h as i32
    }
}

fn pascal(ident: &syn::Ident) -> String {
    let s = ident.to_string();
    let s = s.strip_prefix("r#").unwrap_or(&s);
    s.split('_').filter(|p| !p.is_empty()).map(|p| p[..1].to_uppercase() + &p[1..]).collect()
}

/// The last path segment's name and its first generic type argument.
fn segment(ty: &Type) -> Option<(String, Option<&Type>)> {
    let Type::Path(p) = ty else { return None };
    let seg = p.path.segments.last()?;
    let arg = match &seg.arguments {
        PathArguments::AngleBracketed(a) => a.args.iter().find_map(|g| match g {
            GenericArgument::Type(t) => Some(t),
            _ => None,
        }),
        _ => None,
    };
    Some((seg.ident.to_string(), arg))
}

/// Rejects types the wire format has no encoding for, naming the field.
fn check_type(ty: &Type, field: &syn::Ident) -> syn::Result<()> {
    let bad = |why: &str| Err(Error::new(ty.span(), format!("field `{field}`: {why}")));
    match ty {
        Type::Reference(_) => bad("references cannot be read into; use an owned type"),
        Type::Ptr(_) | Type::FnPtr(_) | Type::TraitObject(_) | Type::ImplTrait(_) | Type::Never(_) => {
            bad("this type has no Nino encoding")
        }
        Type::Slice(_) => bad("use Vec<T> for a sequence"),
        Type::Array(a) => check_type(&a.elem, field),
        Type::Tuple(t) => t.elems.iter().try_for_each(|e| check_type(e, field)),
        Type::Path(p) => {
            if let Some(seg) = p.path.segments.last() {
                match seg.ident.to_string().as_str() {
                    "usize" | "isize" => {
                        return bad("usize and isize have no fixed size on the wire; use u64/i64 (or u32/i32)")
                    }
                    "char" => {
                        return bad(
                            "a Rust char is not a .NET char: use u16 for a UTF-16 code unit (C# char) or nino::Rune",
                        )
                    }
                    "str" => return bad("use String"),
                    _ => {}
                }
                if let PathArguments::AngleBracketed(a) = &seg.arguments {
                    for g in &a.args {
                        if let GenericArgument::Type(t) = g {
                            check_type(t, field)?;
                        }
                    }
                }
            }
            Ok(())
        }
        _ => Ok(()),
    }
}

/// The `[NinoTypeLayout]` string, parsed.
struct Layout {
    format: Format,
    header: String,
    raw: bool,
    track: bool,
    /// `deferrable=`, which older generators leave out.
    deferrable: Option<bool>,
    type_id: i32,
    /// name, encoding, key, former keys.
    members: Vec<(String, String, Option<i32>, Vec<i32>)>,
    raw_body: String,
}

fn split_top(s: &str, sep: char) -> Vec<String> {
    let (mut parts, mut depth, mut cur) = (Vec::new(), 0i32, String::new());
    for c in s.chars() {
        match c {
            '(' | '<' | '{' | '[' => depth += 1,
            ')' | '>' | '}' | ']' => depth -= 1,
            _ => {}
        }
        if c == sep && depth == 0 {
            parts.push(std::mem::take(&mut cur));
        } else {
            cur.push(c);
        }
    }
    parts.push(cur);
    parts
}

fn parse_hex(s: &str) -> Option<i32> {
    u32::from_str_radix(s.strip_prefix("0x")?, 16).ok().map(|v| v as i32)
}

fn parse_layout(lit: &LitStr) -> syn::Result<Layout> {
    let text = lit.value();
    let err = |m: &str| Error::new(lit.span(), format!("layout: {m}"));
    let mut get = std::collections::HashMap::new();
    for part in text.split("; ") {
        let (k, v) = part.split_once('=').ok_or_else(|| err("expected key=value parts separated by \"; \""))?;
        get.insert(k.to_string(), v.to_string());
    }
    let field = |k: &str| get.get(k).cloned().ok_or_else(|| err(&format!("no {k}=")));
    let format = match field("format")?.as_str() {
        "Positional" => Format::Positional,
        "VersionTolerant" => Format::VersionTolerant,
        "Keyed" => Format::Keyed,
        f => return Err(err(&format!("unknown format {f}"))),
    };
    let raw = field("raw")? == "true";
    let body = field("members")?;
    let mut members = Vec::new();
    if !raw && !body.is_empty() {
        for entry in split_top(&body, ';') {
            if entry.is_empty() {
                continue;
            }
            let mut parts = entry.splitn(3, ':');
            let name = parts.next().unwrap_or_default().to_string();
            let _ty = parts.next().ok_or_else(|| err(&format!("member {entry}: no type")))?;
            let mut enc = parts.next().ok_or_else(|| err(&format!("member {entry}: no encoding")))?.to_string();
            let (mut key, mut former) = (None, Vec::new());
            if let Some(i) = enc.find(":key=") {
                let rest = enc[i + 5..].to_string();
                enc.truncate(i);
                let (k, f) = match rest.split_once(":former=") {
                    Some((k, f)) => (k.to_string(), Some(f.to_string())),
                    None => (rest, None),
                };
                key = Some(parse_hex(&k).ok_or_else(|| err(&format!("member {name}: bad key {k}")))?);
                if let Some(f) = f {
                    for x in f.split(',') {
                        former.push(parse_hex(x).ok_or_else(|| err(&format!("member {name}: bad former key {x}")))?);
                    }
                }
            }
            members.push((name, enc, key, former));
        }
    }
    Ok(Layout {
        format,
        header: field("header")?,
        raw,
        track: field("trackReferences")? == "true",
        deferrable: match get.get("deferrable").map(String::as_str) {
            None => None,
            Some("true") => Some(true),
            Some("false") => Some(false),
            Some(d) => return Err(err(&format!("deferrable={d} is not true or false"))),
        },
        type_id: parse_hex(&field("id")?).ok_or_else(|| err("bad id"))?,
        members,
        raw_body: body,
    })
}

fn expand(input: &DeriveInput, side: Side) -> syn::Result<Tokens> {
    let opts = type_opts(&input.attrs)?;
    let krate = opts.krate.clone().unwrap_or_else(|| syn::parse_quote!(::nino));
    match &input.data {
        Data::Struct(s) => expand_struct(input, s, opts, &krate, side),
        Data::Enum(e) => expand_enum(input, e, opts, &krate, side),
        Data::Union(u) => Err(Error::new(u.union_token.span, "a union has no Nino encoding")),
    }
}

// ------------------------------------------------------------------------------------------------- structs

fn expand_struct(
    input: &DeriveInput,
    data: &syn::DataStruct,
    opts: TypeOpts,
    krate: &syn::Path,
    side: Side,
) -> syn::Result<Tokens> {
    let layout = opts.layout.as_ref().map(parse_layout).transpose()?;
    if let Some(l) = &layout {
        if l.track {
            return Err(Error::new(
                opts.layout.as_ref().map_or(Span::call_site(), |s| s.span()),
                "reference tracking (trackReferences=true) is not supported by the derive: use the code nino-gen writes (nino::Shared)",
            ));
        }
    }
    // Format and kind: from the attributes, else from the layout, else plain class.
    let format = match (opts.format, &layout) {
        (Some((f, span)), Some(l)) if f != l.format => {
            return Err(Error::new(span, format!("the layout says format {:?}", l.format)));
        }
        (Some((f, _)), _) => f,
        (None, Some(l)) => l.format,
        (None, None) => Format::Positional,
    };
    let layout_kind = layout.as_ref().map(|l| match (l.raw, l.header.as_str()) {
        (true, _) => Kind::Raw,
        (false, "None") => Kind::Struct,
        (false, "TypeId") => Kind::Open,
        _ => Kind::Class,
    });
    let kind = match (opts.kind, layout_kind) {
        (Some((k, span)), Some(lk)) if k != lk => {
            return Err(Error::new(span, format!("the layout says kind {lk:?}")));
        }
        (Some((k, _)), _) => k,
        (None, Some(lk)) => lk,
        (None, None) => Kind::Class,
    };
    // Deferrable: from the attribute, else from the layout, else deferred (most classes are).
    let deferrable = match (opts.deferrable, layout.as_ref().and_then(|l| l.deferrable)) {
        (Some((d, span)), Some(ld)) if d != ld => {
            return Err(Error::new(span, format!("the layout says deferrable={ld}")));
        }
        (Some((d, _)), _) => d,
        (None, Some(ld)) => ld,
        (None, None) => true,
    };
    if kind == Kind::Raw && format != Format::Positional {
        return Err(Error::new(Span::call_site(), "a raw struct has no format: it is its memory"));
    }
    if kind != Kind::Raw && (opts.pack.is_some() || opts.size.is_some()) {
        return Err(Error::new(Span::call_site(), "pack and size apply to kind = \"raw\" only"));
    }

    let fields: Vec<&syn::Field> = match &data.fields {
        Fields::Named(n) => n.named.iter().collect(),
        Fields::Unit => Vec::new(),
        Fields::Unnamed(u) => {
            return Err(Error::new(u.span(), "tuple structs have no member names: use named fields"));
        }
    };
    let mut members = Vec::new();
    for f in &fields {
        let fo = field_opts(f)?;
        let ident = f.ident.as_ref().ok_or_else(|| Error::new(f.span(), "unnamed field"))?;
        if fo.skip {
            if fo.index.is_some() || fo.key.is_some() || fo.utf8.is_some() {
                return Err(Error::new(
                    ident.span(),
                    format!("field `{ident}`: a skipped field takes no other attribute"),
                ));
            }
            continue;
        }
        check_type(&f.ty, ident)?;
        if let Some(span) = fo.utf8 {
            let ok = match segment(&f.ty) {
                Some((s, _)) if s == "String" => true,
                Some((s, Some(inner))) if s == "Option" => matches!(segment(inner), Some((i, _)) if i == "String"),
                _ => false,
            };
            if !ok {
                return Err(Error::new(span, format!("field `{ident}`: utf8 applies to String or Option<String>")));
            }
            if kind == Kind::Raw {
                return Err(Error::new(span, format!("field `{ident}`: a raw struct holds no strings")));
            }
        }
        if format != Format::Keyed {
            if let Some((_, span)) = fo.key.as_ref().or(fo.former.first()) {
                return Err(Error::new(*span, format!("field `{ident}`: key and former apply to format = \"keyed\"")));
            }
        }
        let cs_name = fo.name.clone().unwrap_or_else(|| pascal(ident));
        members.push(Member { ident, ty: &f.ty, opts: fo, cs_name });
    }
    // The .NET member order: by index when given (all or none), else declaration order.
    let indexed = members.iter().filter(|m| m.opts.index.is_some()).count();
    if indexed != 0 && indexed != members.len() {
        let m = members.iter().find(|m| m.opts.index.is_none()).map_or(Span::call_site(), |m| m.ident.span());
        return Err(Error::new(m, "every field (or none) has an index"));
    }
    if indexed != 0 {
        members.sort_by_key(|m| m.opts.index.map(|i| i.0));
        for w in members.windows(2) {
            if w[0].opts.index.map(|i| i.0) == w[1].opts.index.map(|i| i.0) {
                let span = w[1].opts.index.map_or(Span::call_site(), |i| i.1);
                return Err(Error::new(span, format!("field `{}`: index used twice", w[1].ident)));
            }
        }
    }
    // Keys: unique, former names included.
    let mut keys: Vec<(i32, Vec<i32>)> = Vec::new();
    if format == Format::Keyed {
        let mut seen: std::collections::HashMap<i32, String> = std::collections::HashMap::new();
        for m in &members {
            let (key_name, span) = m.opts.key.clone().unwrap_or((m.cs_name.clone(), m.ident.span()));
            let key = fnv(&key_name);
            let mut all = vec![(key, key_name, span)];
            all.extend(m.opts.former.iter().map(|(n, s)| (fnv(n), n.clone(), *s)));
            for (k, n, s) in &all {
                if let Some(other) = seen.insert(*k, n.clone()) {
                    return Err(Error::new(
                        *s,
                        format!(
                            "field `{}`: key \"{n}\" (0x{:08X}) is already the key of \"{other}\"",
                            m.ident, *k as u32
                        ),
                    ));
                }
            }
            keys.push((key, all.iter().skip(1).map(|x| x.0).collect()));
        }
    }
    let mut checks = Tokens::new();
    if let Some(l) = &layout {
        checks = check_layout(
            l,
            opts.layout.as_ref().map_or(Span::call_site(), |s| s.span()),
            &members,
            &keys,
            kind,
            krate,
            &input.ident,
        )?;
    }
    let type_id = match (&opts.id, &layout) {
        (Some(Id::Name(s)), _) => quote!(#krate::type_id(#s)),
        (Some(Id::Value(v)), _) => quote!(#v),
        (None, Some(l)) if l.type_id != 0 && kind != Kind::Raw => {
            let v = l.type_id;
            quote!(#v)
        }
        _ => quote!(0),
    };

    let name = &input.ident;
    if kind == Kind::Raw {
        if !input.generics.params.is_empty() {
            return Err(Error::new(input.generics.span(), "a raw struct is not generic"));
        }
        return Ok(raw_struct(name, &members, &opts, krate, side, checks));
    }
    let (impl_g, ty_g, where_g) = input.generics.split_for_impl();
    let mut preds: Vec<Tokens> = where_g.map(|w| w.predicates.iter().map(|p| quote!(#p)).collect()).unwrap_or_default();
    for p in input.generics.type_params() {
        let id = &p.ident;
        preds.push(quote!(#id: 'static));
    }
    let bound = match side {
        Side::Read => quote!(#krate::NinoRead),
        Side::Write => quote!(#krate::NinoWrite),
    };
    // Bounds only for fields that mention a type parameter. A bound on a field that holds the type itself would never
    // resolve: its parameters are bounded instead.
    let own = Own::new(input);
    for m in members.iter().filter(|m| m.opts.utf8.is_none()) {
        let ty = m.ty;
        if own.held_by(ty) {
            preds.extend(own.params.iter().filter(|p| mentions(ty, &[**p])).map(|p| quote!(#p: #bound)));
        } else if own.generic(ty) {
            preds.push(quote!(#ty: #bound));
        }
    }
    let where_clause = quote!(where #(#preds,)*);
    let body = match side {
        Side::Read => read_body(&members, &keys, format, krate),
        Side::Write => write_body(&members, &keys, format, krate),
    };
    let prefetch = prefetch_items(&members, krate);
    let tokens = match (side, kind) {
        (Side::Read, Kind::Class) => quote! {
            impl #impl_g #krate::NinoReadBody for #name #ty_g #where_clause {
                const DEFERRABLE: bool = #deferrable;
                const TYPE_ID: i32 = #type_id;
                #[inline]
                fn read_body(&mut self, r: &mut #krate::Reader<'_>) -> #krate::Result<()> {
                    #body
                    ::core::result::Result::Ok(())
                }
            }
            impl #impl_g #krate::NinoRead for #name #ty_g #where_clause {
                const MAY_DEFER: bool = true;
                #krate::sealed_read!();
            }
        },
        (Side::Write, Kind::Class) => quote! {
            impl #impl_g #krate::NinoWriteBody for #name #ty_g #where_clause {
                const DEFERRABLE: bool = #deferrable;
                const TYPE_ID: i32 = #type_id;
                #[inline]
                fn write_body<'a>(&'a self, w: &mut #krate::Writer<'a>) -> #krate::Result<()> {
                    #body
                    ::core::result::Result::Ok(())
                }
            }
            impl #impl_g #krate::NinoWrite for #name #ty_g #where_clause {
                #prefetch
                #krate::sealed_write!();
            }
        },
        (Side::Read, Kind::Open) => quote! {
            impl #impl_g #krate::NinoReadBody for #name #ty_g #where_clause {
                const DEFERRABLE: bool = #deferrable;
                const TYPE_ID: i32 = #type_id;
                #[inline]
                fn read_body(&mut self, r: &mut #krate::Reader<'_>) -> #krate::Result<()> {
                    #body
                    ::core::result::Result::Ok(())
                }
            }
            impl #impl_g #krate::NinoRead for #name #ty_g #where_clause {
                const MAY_DEFER: bool = true;
                const MIN_SIZE: usize = 4;
                #[inline]
                fn read(r: &mut #krate::Reader<'_>) -> #krate::Result<Self> {
                    Self::read_option(r)?.ok_or_else(|| #krate::Error::of(#krate::ErrorKind::UnexpectedNull))
                }
                /// Its type id (0 = null), then its body: a class that is not sealed, read as itself.
                #[inline]
                fn read_option(r: &mut #krate::Reader<'_>) -> #krate::Result<::core::option::Option<Self>> {
                    let id = r.i32()?;
                    if id == 0 {
                        return ::core::result::Result::Ok(::core::option::Option::None);
                    }
                    if id != <Self as #krate::NinoReadBody>::TYPE_ID {
                        return ::core::result::Result::Err(#krate::Error::new(#krate::ErrorKind::UnknownTypeId, id));
                    }
                    r.read_class().map(::core::option::Option::Some)
                }
                /// An object the slot holds is read into, `None` gets a new one.
                #[inline]
                fn read_option_into(
                    slot: &mut ::core::option::Option<Self>,
                    r: &mut #krate::Reader<'_>,
                ) -> #krate::Result<()> {
                    let id = r.i32()?;
                    if id == 0 {
                        *slot = ::core::option::Option::None;
                        return ::core::result::Result::Ok(());
                    }
                    if id != <Self as #krate::NinoReadBody>::TYPE_ID {
                        return ::core::result::Result::Err(#krate::Error::new(#krate::ErrorKind::UnknownTypeId, id));
                    }
                    match slot {
                        ::core::option::Option::Some(value) => r.read_class_into(value),
                        ::core::option::Option::None => {
                            *slot = ::core::option::Option::Some(r.read_class()?);
                            ::core::result::Result::Ok(())
                        }
                    }
                }
            }
            const _: () = assert!(#type_id != 0, "kind = \"open\" needs a type id: #[nino(id = ...)] or a layout");
        },
        (Side::Write, Kind::Open) => quote! {
            impl #impl_g #krate::NinoWriteBody for #name #ty_g #where_clause {
                const DEFERRABLE: bool = #deferrable;
                const TYPE_ID: i32 = #type_id;
                #[inline]
                fn write_body<'a>(&'a self, w: &mut #krate::Writer<'a>) -> #krate::Result<()> {
                    #body
                    ::core::result::Result::Ok(())
                }
            }
            impl #impl_g #krate::NinoWrite for #name #ty_g #where_clause {
                #prefetch
                #[inline]
                fn write<'a>(&'a self, w: &mut #krate::Writer<'a>) -> #krate::Result<()> {
                    w.i32(<Self as #krate::NinoWriteBody>::TYPE_ID);
                    w.write_class(self)
                }
                #[inline]
                fn write_option<'a>(
                    value: ::core::option::Option<&'a Self>,
                    w: &mut #krate::Writer<'a>,
                ) -> #krate::Result<()> {
                    match value {
                        ::core::option::Option::Some(v) => v.write(w),
                        ::core::option::Option::None => {
                            w.i32(0);
                            ::core::result::Result::Ok(())
                        }
                    }
                }
            }
        },
        (Side::Read, _) => {
            let fixed = if format == Format::Positional { fixed_items(&members, krate, side) } else { quote!() };
            let defers: Vec<Tokens> =
                members.iter().filter(|m| m.opts.utf8.is_none()).map(|m| own.may_defer(m.ty, krate)).collect();
            let min = if format == Format::Positional {
                let parts = members.iter().map(|m| match m.opts.utf8 {
                    // A string written as UTF-8 takes one byte at least (null or empty: its header alone).
                    Some(_) => quote!(1usize),
                    None => {
                        let ty = m.ty;
                        quote!(<#ty as #krate::NinoRead>::MIN_SIZE)
                    }
                });
                quote!(0usize #(.saturating_add(#parts))*)
            } else {
                quote!(4usize)
            };
            quote! {
                impl #impl_g #krate::NinoReadBody for #name #ty_g #where_clause {
                    const TYPE_ID: i32 = #type_id;
                    #[inline]
                    fn read_body(&mut self, r: &mut #krate::Reader<'_>) -> #krate::Result<()> {
                        #body
                        ::core::result::Result::Ok(())
                    }
                }
                impl #impl_g #krate::NinoRead for #name #ty_g #where_clause {
                    const MAY_DEFER: bool = false #(|| #defers)*;
                    const MIN_SIZE: usize = #min;
                    #fixed
                    /// A struct: its members, no header. A macro sees no other type, so every struct counts towards the
                    /// depth limit but one of a fixed size, which cannot hold itself.
                    #[inline]
                    fn read(r: &mut #krate::Reader<'_>) -> #krate::Result<Self> {
                        let mut value = <Self as ::core::default::Default>::default();
                        #krate::NinoRead::read_into(&mut value, r)?;
                        ::core::result::Result::Ok(value)
                    }
                    /// Each member read into its current value.
                    #[inline]
                    fn read_into(&mut self, r: &mut #krate::Reader<'_>) -> #krate::Result<()> {
                        if <Self as #krate::NinoRead>::FIXED_SIZE != 0 {
                            return #krate::NinoReadBody::read_body(self, r);
                        }
                        let outer = r.enter_struct()?;
                        let result = #krate::NinoReadBody::read_body(self, r);
                        r.leave_struct(outer);
                        result
                    }
                }
            }
        }
        (Side::Write, _) => {
            let fixed = if format == Format::Positional { fixed_items(&members, krate, side) } else { quote!() };
            quote! {
            impl #impl_g #krate::NinoWriteBody for #name #ty_g #where_clause {
                const TYPE_ID: i32 = #type_id;
                #[inline]
                fn write_body<'a>(&'a self, w: &mut #krate::Writer<'a>) -> #krate::Result<()> {
                    #body
                    ::core::result::Result::Ok(())
                }
            }
            impl #impl_g #krate::NinoWrite for #name #ty_g #where_clause {
                #prefetch
                #fixed
                #[inline]
                fn write<'a>(&'a self, w: &mut #krate::Writer<'a>) -> #krate::Result<()> {
                    if <Self as #krate::NinoWrite>::FIXED_SIZE != 0 {
                        return #krate::NinoWriteBody::write_body(self, w);
                    }
                    let outer = w.enter_struct()?;
                    let result = #krate::NinoWriteBody::write_body(self, w);
                    w.exit_struct(outer);
                    result
                }
            }
            }
        }
    };
    // Layout checks once, on the read side (or the write side when only it is derived, both is harmless).
    Ok(quote! {
        #tokens
        const _: () = { #checks };
    })
}

/// `NinoWrite::PREFETCH_BYTES` and the two prefetch stages of a type with members: the sum of its members' bytes, and each
/// member's stage in turn (a member whose type points nowhere adds 0 and asks for nothing, so a type of numbers has
/// what the defaults give). The members written as UTF-8 (`utf8`) are left out: their type need not be `NinoWrite`.
fn prefetch_items(members: &[Member], krate: &syn::Path) -> Tokens {
    let members: Vec<&Member> = members.iter().filter(|m| m.opts.utf8.is_none()).collect();
    if members.is_empty() {
        return quote!();
    }
    let tys = members.iter().map(|m| m.ty);
    let fields: Vec<&syn::Ident> = members.iter().map(|m| m.ident).collect();
    quote! {
        const PREFETCH_BYTES: usize = 0usize #(.saturating_add(<#tys as #krate::NinoWrite>::PREFETCH_BYTES))*;
        #[inline(always)]
        fn prefetch(&self) {
            #(#krate::NinoWrite::prefetch(&self.#fields);)*
        }
        #[inline(always)]
        fn prefetch_members(&self) {
            #(#krate::NinoWrite::prefetch_members(&self.#fields);)*
        }
    }
}

/// `FIXED_SIZE` and its codec for a plain struct whose members are all fixed-size on the wire (numbers, `bool`,
/// dates, raw structs, tuples of these): their sizes added up ([`nino::sum_fixed_sizes`]), else 0, as a tuple's. A list of
/// it is then one block: one length check, each element decoded or encoded from its own bytes. The templates write
/// the same for the structs .NET finds of fixed size. Members written as UTF-8 make it variable-size: nothing is
/// emitted.
fn fixed_items(members: &[Member], krate: &syn::Path, side: Side) -> Tokens {
    if members.is_empty() || members.iter().any(|m| m.opts.utf8.is_some()) {
        return quote!();
    }
    let tys: Vec<&Type> = members.iter().map(|m| m.ty).collect();
    let fields: Vec<&syn::Ident> = members.iter().map(|m| m.ident).collect();
    match side {
        Side::Read => quote! {
            const FIXED_SIZE: usize = #krate::sum_fixed_sizes(&[#(<#tys as #krate::NinoRead>::FIXED_SIZE),*]);
            #[allow(clippy::field_reassign_with_default)]
            #[inline]
            fn decode_fixed(mut b: &[u8]) -> #krate::Result<Self> {
                let mut v = <Self as ::core::default::Default>::default();
                #(v.#fields = #krate::decode_member(&mut b)?;)*
                ::core::result::Result::Ok(v)
            }
        },
        Side::Write => quote! {
            const FIXED_SIZE: usize = #krate::sum_fixed_sizes(&[#(<#tys as #krate::NinoWrite>::FIXED_SIZE),*]);
            #[inline]
            fn encode_fixed(&self, mut out: &mut [u8]) {
                #(#krate::encode_member(&self.#fields, &mut out);)*
            }
        },
    }
}

/// Whether `ty` names one of `names`.
fn mentions(ty: &Type, names: &[&syn::Ident]) -> bool {
    fn any(tokens: Tokens, names: &[&syn::Ident]) -> bool {
        tokens.into_iter().any(|t| match t {
            proc_macro2::TokenTree::Ident(i) => names.iter().any(|n| i == **n),
            proc_macro2::TokenTree::Group(g) => any(g.stream(), names),
            _ => false,
        })
    }
    any(quote!(#ty), names)
}

/// The types of the wire format that hold no other type, by name.
#[rustfmt::skip]
const SCALARS: &[&str] = &[
    "bool", "u8", "i8", "u16", "i16", "u32", "i32", "u64", "i64", "u128", "i128", "f32", "f64", "String",
    "BigInteger", "BitArray", "DateOnly", "DateTime", "DateTimeOffset", "Decimal", "Guid", "Half", "Rune", "TimeOnly",
    "TimeSpan", "Utf8", "Version", "WideString",
];

/// The type a derive is on, as its members may name it: `Self`, or its name with its own parameters.
struct Own<'a> {
    name: &'a syn::Ident,
    this: syn::Ident,
    params: Vec<&'a syn::Ident>,
    /// Its type and constant parameters: the arguments a member that holds it gives it.
    args: Vec<&'a syn::Ident>,
}

impl<'a> Own<'a> {
    fn new(input: &'a DeriveInput) -> Self {
        Own {
            name: &input.ident,
            this: syn::Ident::new("Self", Span::call_site()),
            params: input.generics.type_params().map(|p| &p.ident).collect(),
            args: input
                .generics
                .params
                .iter()
                .filter_map(|p| match p {
                    GenericParam::Type(t) => Some(&t.ident),
                    GenericParam::Const(c) => Some(&c.ident),
                    GenericParam::Lifetime(_) => None,
                })
                .collect(),
        }
    }

    /// Whether `ty` names the type anywhere.
    fn held_by(&self, ty: &Type) -> bool {
        mentions(ty, &[self.name, &self.this])
    }

    /// Whether `ty` names a type parameter.
    fn generic(&self, ty: &Type) -> bool {
        mentions(ty, &self.params)
    }

    /// Whether `ty` is the type itself. With other arguments, or behind a path, it may be another type.
    fn is(&self, ty: &Type) -> bool {
        let Type::Path(p) = ty else { return false };
        if p.qself.is_some() || p.path.segments.len() != 1 {
            return false;
        }
        let seg = &p.path.segments[0];
        let args = type_args(seg);
        seg.ident == self.this
            || (seg.ident == *self.name
                && args.len() == self.args.len()
                && args.iter().zip(&self.args).all(|(a, own)| matches!(a, Type::Path(a) if a.path.is_ident(*own))))
    }

    /// The `MAY_DEFER` a member of type `ty` adds to its struct's. Exactly the member type's wherever that cannot lead
    /// back to this struct, whose constant would then be defined through itself and not compile:
    /// - the struct itself adds nothing to what its other members say;
    /// - another type of the user's, held through a collection or a `Box`, may hold this struct in turn, which a macro
    ///   cannot see: `true`, right for any type. It costs an element of a list of this struct the look for bodies to
    ///   put in place later (two branches), and never changes what is read.
    fn may_defer(&self, ty: &Type, krate: &syn::Path) -> Tokens {
        if self.generic(ty) && !self.held_by(ty) {
            // What is bounded is the whole type, not the parameter.
            return quote!(<#ty as #krate::NinoRead>::MAY_DEFER);
        }
        self.may_defer_at(ty, false, krate)
    }

    /// [`Own::may_defer`] of a part of a member's type; `held`: through a collection or a `Box`.
    fn may_defer_at(&self, ty: &Type, held: bool, krate: &syn::Path) -> Tokens {
        let exact = quote!(<#ty as #krate::NinoRead>::MAY_DEFER);
        match ty {
            Type::Tuple(t) => {
                let items = t.elems.iter().map(|e| self.may_defer_at(e, held, krate));
                return quote!((false #(|| #items)*));
            }
            // An array holds raw values only.
            Type::Array(_) => return exact,
            _ => {}
        }
        if self.is(ty) {
            return quote!(false);
        }
        if self.leaf(ty) {
            return exact;
        }
        let Type::Path(p) = ty else { return quote!(true) };
        let Some(seg) = p.path.segments.last() else { return quote!(true) };
        let args = type_args(seg);
        match (seg.ident.to_string().as_str(), args.as_slice()) {
            ("Option", [item]) => self.may_defer_at(item, held, krate),
            ("Box" | "Vec" | "VecDeque" | "Grid", [item]) => self.may_defer_at(item, true, krate),
            // A map says what its values say: a hasher may follow them.
            ("HashMap" | "BTreeMap" | "IndexMap", [_, value, ..]) => self.may_defer_at(value, true, krate),
            // The same for every item.
            ("HashSet" | "BTreeSet" | "IndexSet" | "NullableSlot" | "NinoNullable" | "Shared", _) => exact,
            (_, []) if !held => exact,
            (_, [_, ..]) if !held && args.iter().all(|a| self.leaf(a)) => exact,
            _ => quote!(true),
        }
    }

    /// Whether `ty` is a type that cannot hold this struct: one of [`SCALARS`], or a type parameter.
    fn leaf(&self, ty: &Type) -> bool {
        let Type::Path(p) = ty else { return false };
        p.path.get_ident().is_some_and(|i| self.params.contains(&i))
            || p.path.segments.last().is_some_and(|s| s.arguments.is_empty() && SCALARS.iter().any(|n| s.ident == n))
    }
}

/// The type arguments of a path segment, in order.
fn type_args(seg: &syn::PathSegment) -> Vec<&Type> {
    let PathArguments::AngleBracketed(a) = &seg.arguments else { return Vec::new() };
    a.args
        .iter()
        .filter_map(|g| match g {
            GenericArgument::Type(t) => Some(t),
            _ => None,
        })
        .collect()
}

/// The statement reading member `m` into its current value in `self` ([`NinoRead::read_into`]).
fn read_member(m: &Member, krate: &syn::Path) -> Tokens {
    let field = m.ident;
    let ty = m.ty;
    if m.opts.utf8.is_some() {
        let optional = matches!(segment(ty), Some((s, _)) if s == "Option");
        return if optional {
            quote!(self.#field = r.utf8()?;)
        } else {
            quote!(self.#field = r.utf8()?.ok_or_else(|| #krate::Error::of(#krate::ErrorKind::UnexpectedNull))?;)
        };
    }
    quote_spanned! {at(ty)=>
        r.read_member_into::<#ty>(&mut self.#field, |p: &mut dyn ::core::any::Any| -> ::core::option::Option<&mut dyn ::core::any::Any> {
            ::core::option::Option::Some(&mut p.downcast_mut::<Self>()?.#field as &mut dyn ::core::any::Any)
        })?;
    }
}

fn write_member(m: &Member) -> Tokens {
    let field = m.ident;
    let ty = m.ty;
    if m.opts.utf8.is_some() {
        let optional = matches!(segment(ty), Some((s, _)) if s == "Option");
        return if optional {
            quote!(w.utf8(self.#field.as_deref())?;)
        } else {
            quote!(w.utf8(::core::option::Option::Some(&self.#field))?;)
        };
    }
    quote_spanned!(at(ty)=> w.write(&self.#field)?;)
}

fn read_body(members: &[Member], keys: &[(i32, Vec<i32>)], format: Format, krate: &syn::Path) -> Tokens {
    match format {
        Format::Positional => {
            let reads = members.iter().map(|m| read_member(m, krate));
            quote!(let _ = &r; #(#reads)*)
        }
        Format::VersionTolerant => {
            let reads = members.iter().map(|m| {
                let e = read_member(m, krate);
                quote!(if r.has_more() { #e })
            });
            quote! {
                let body = r.begin_region()?;
                #(#reads)*
                r.end_region(body, self)?;
            }
        }
        Format::Keyed => {
            let arms = members.iter().zip(keys).map(|(m, (key, former))| {
                let e = read_member(m, krate);
                quote! {
                    if key == #key #(|| key == #former)* {
                        #e
                        r.end_member(member, self)?;
                        continue;
                    }
                }
            });
            quote! {
                let body = r.begin_region()?;
                while r.has_more() {
                    let key = r.i32()?;
                    let member = r.begin_region()?;
                    #(#arms)*
                    r.end_region(member, self)?;
                }
                r.end_region(body, self)?;
            }
        }
    }
}

fn write_body(members: &[Member], keys: &[(i32, Vec<i32>)], format: Format, _krate: &syn::Path) -> Tokens {
    match format {
        Format::Positional => {
            let writes = members.iter().map(write_member);
            quote!(let _ = &w; #(#writes)*)
        }
        Format::VersionTolerant => {
            let writes = members.iter().map(write_member);
            quote! {
                let body = w.begin_region();
                #(#writes)*
                w.end_region(body)?;
            }
        }
        Format::Keyed => {
            let writes = members.iter().zip(keys).map(|(m, (key, _))| {
                let wm = write_member(m);
                quote! {
                    w.i32(#key);
                    let member = w.begin_region();
                    #wm
                    w.end_region(member)?;
                }
            });
            quote! {
                let body = w.begin_region();
                #(#writes)*
                w.end_region(body)?;
            }
        }
    }
}

/// The number of values a member's encoding gives its field (`raw(4)*3`: 3, the specification, 5.2), or `None` for one
/// value, and the encoding of one.
fn repeated(enc: &str) -> (&str, Option<usize>) {
    match enc.rsplit_once('*').map(|(one, n)| (one, n.parse())) {
        Some((one, Ok(n))) => (one, Some(n)),
        _ => (enc, None),
    }
}

/// Checks a field written as raw memory: its size, `raw(4)*3` being an array of 3 values. Nothing on the wire tells
/// one length from another, so an array field with any other encoding is an error.
fn check_size(enc: &str, m: &Member, krate: &syn::Path) -> syn::Result<Tokens> {
    let (one, count) = repeated(enc);
    if count.is_none() && matches!(m.ty, Type::Array(_)) {
        return Err(Error::new(m.ident.span(), format!("layout: field `{}` is {enc}, not an array", m.ident)));
    }
    let size = one.strip_prefix("raw(").and_then(|r| r.split_once(')')).and_then(|(n, _)| n.parse::<usize>().ok());
    let Some(size) = size.and_then(|n| n.checked_mul(count.unwrap_or(1))) else {
        return Ok(Tokens::new());
    };
    let ty = m.ty;
    let values = count.map_or(String::new(), |n| format!("{n} values, "));
    let msg = format!("layout: field `{}` is {values}{size} bytes", m.ident);
    Ok(quote_spanned!(ty.span()=> assert!(<#ty as #krate::Raw>::SIZE == #size, #msg);))
}

/// Compile-time checks of the struct against its published layout: member names and order, keys, string
/// encodings, sizes of primitives and arrays; for a raw struct, its size and its fields' offsets and sizes.
fn check_layout(
    l: &Layout,
    span: Span,
    members: &[Member],
    keys: &[(i32, Vec<i32>)],
    kind: Kind,
    krate: &syn::Path,
    name: &syn::Ident,
) -> syn::Result<Tokens> {
    let err = |m: String| Err(Error::new(span, format!("layout: {m}")));
    let header_ok = match kind {
        Kind::Class => l.header == "Presence",
        Kind::Open => l.header == "TypeId",
        Kind::Struct | Kind::Raw => l.header == "None",
    };
    if !header_ok {
        return err(format!("header={} does not match kind {kind:?}", l.header));
    }
    if kind == Kind::Raw {
        // raw(N){A:byte@0:raw(1),...}: the size and each field's offset, checked by the compiler.
        let Some(rest) = l.raw_body.strip_prefix("raw(") else {
            return Ok(Tokens::new());
        };
        let (n, fields) = rest.split_once(')').unwrap_or((rest, ""));
        let size: usize = n.parse().map_err(|_| Error::new(span, "layout: bad raw size"))?;
        let mut asserts = Vec::new();
        let fields = fields.strip_prefix('{').and_then(|f| f.strip_suffix('}')).unwrap_or(fields);
        let parsed: Vec<(String, usize, String)> = if fields.is_empty() {
            Vec::new()
        } else {
            split_top(fields, ',')
                .iter()
                .filter_map(|f| {
                    let (name, rest) = f.split_once(':')?;
                    let (_, rest) = rest.split_once('@')?;
                    let (off, enc) = rest.split_once(':')?;
                    Some((name.to_string(), off.parse().ok()?, enc.to_string()))
                })
                .collect()
        };
        if parsed.len() != members.len() {
            return err(format!("{} raw fields, the struct has {}", parsed.len(), members.len()));
        }
        for (i, ((name, off, enc), m)) in parsed.iter().zip(members).enumerate() {
            if *name != m.cs_name {
                return Err(Error::new(m.ident.span(), format!("layout: field {i} is `{name}`, not `{}`", m.cs_name)));
            }
            let msg = format!("layout: field `{}` is not at offset {off}", m.ident);
            asserts.push(quote!(assert!(OFFSETS[#i] == #off, #msg);));
            asserts.push(check_size(enc, m, krate)?);
        }
        // Last: a field of another size is named above.
        asserts.push(quote!(assert!(<#name as #krate::Raw>::SIZE == #size, "layout: the raw size differs");));
        return Ok(quote!(#(#asserts)*));
    }
    if l.members.len() != members.len() {
        return err(format!(
            "{} members ({}), the struct has {}",
            l.members.len(),
            l.members.iter().map(|m| m.0.as_str()).collect::<Vec<_>>().join(", "),
            members.len()
        ));
    }
    let mut asserts = Vec::new();
    for (i, ((name, enc, key, former), m)) in l.members.iter().zip(members).enumerate() {
        let here = m.ident.span();
        if *name != m.cs_name {
            return Err(Error::new(
                here,
                format!("layout: member {i} is `{name}`; this field is `{}` (#[nino(name = ...)] or index)", m.cs_name),
            ));
        }
        let utf8 = enc == "utf8";
        if utf8 != m.opts.utf8.is_some() {
            return Err(Error::new(
                here,
                format!(
                    "layout: field `{}` is written as {enc}{}",
                    m.ident,
                    if utf8 { ": add #[nino(utf8)]" } else { "" }
                ),
            ));
        }
        if let (Some(k), Some((mine, my_former))) = (key, keys.get(i)) {
            if k != mine {
                return Err(Error::new(
                    here,
                    format!(
                        "layout: field `{}` has key 0x{:08X}, not 0x{:08X} (#[nino(key = ...)])",
                        m.ident, *k as u32, *mine as u32
                    ),
                ));
            }
            if former != my_former {
                return Err(Error::new(here, format!("layout: field `{}` has other former keys", m.ident)));
            }
        }
        // A Rust primitive or an array: the size must match (another type may be the user's own, which has none).
        let primitive = segment(m.ty).is_some_and(|(prim, _)| PRIMITIVES.contains(&prim.as_str()));
        if primitive || matches!(m.ty, Type::Array(_)) || repeated(enc).1.is_some() {
            asserts.push(check_size(enc, m, krate)?);
        }
    }
    Ok(quote!(#(#asserts)*))
}

const PRIMITIVES: [&str; 12] = ["i8", "u8", "i16", "u16", "i32", "u32", "i64", "u64", "f32", "f64", "bool", "i128"];

/// An unmanaged struct written as its memory in the canonical layout (the specification, 5.2).
fn raw_struct(
    name: &syn::Ident,
    members: &[Member],
    opts: &TypeOpts,
    krate: &syn::Path,
    side: Side,
    checks: Tokens,
) -> Tokens {
    let n = members.len();
    let tys: Vec<&Type> = members.iter().map(|m| m.ty).collect();
    let fields: Vec<&syn::Ident> = members.iter().map(|m| m.ident).collect();
    let idx: Vec<usize> = (0..n).collect();
    let pack = opts.pack.unwrap_or(usize::MAX);
    let min_size = opts.size.unwrap_or(0);
    let layout_fn = format_ident!("__nino_raw_layout_{}", name.to_string().to_lowercase());
    let layout = quote! {
        #[doc(hidden)]
        #[allow(non_snake_case, clippy::all)]
        const fn #layout_fn() -> ([usize; #n], usize, usize) {
            let pack = #pack;
            let mut offsets = [0usize; #n];
            let mut end = 0usize;
            let mut align = 1usize;
            #(
                let a = if <#tys as #krate::Raw>::ALIGN < pack { <#tys as #krate::Raw>::ALIGN } else { pack };
                let off = (end + a - 1) / a * a;
                offsets[#idx] = off;
                if off + <#tys as #krate::Raw>::SIZE > end { end = off + <#tys as #krate::Raw>::SIZE; }
                if a > align { align = a; }
            )*
            let mut size = (end + align - 1) / align * align;
            if size < #min_size { size = #min_size; }
            if size == 0 { size = 1; }
            (offsets, size, align)
        }
    };
    match side {
        Side::Read => quote! {
            #layout
            impl #krate::Raw for #name {
                const SIZE: usize = #layout_fn().1;
                const ALIGN: usize = #layout_fn().2;
                #[inline]
                fn decode_raw(bytes: &[u8]) -> #krate::Result<Self> {
                    const OFFSETS: [usize; #n] = #layout_fn().0;
                    // Whether the members leave bytes uncovered (padding, or a size given larger).
                    const PADDED: bool = 0usize #(+ <#tys as #krate::Raw>::SIZE)* != <#name as #krate::Raw>::SIZE;
                    let bytes = bytes.get(..<Self as #krate::Raw>::SIZE).ok_or_else(|| #krate::Error::of(#krate::ErrorKind::UnexpectedEnd))?;
                    let _ = &OFFSETS;
                    let value = Self {
                        #( #fields: <#tys as #krate::Raw>::decode_raw(bytes.get(OFFSETS[#idx]..).unwrap_or_default())?, )*
                    };
                    // Padding is zero (what .NET writes): written back, the bytes are the same. Members that cover
                    // every byte have checked their own.
                    if PADDED {
                        let mut check = [0u8; <Self as #krate::Raw>::SIZE];
                        #krate::Raw::encode_raw(&value, &mut check);
                        if check[..] != *bytes {
                            return ::core::result::Result::Err(#krate::Error::of(#krate::ErrorKind::InvalidBits));
                        }
                    }
                    ::core::result::Result::Ok(value)
                }
                #[inline]
                fn encode_raw(&self, out: &mut [u8]) {
                    const OFFSETS: [usize; #n] = #layout_fn().0;
                    let _ = (&OFFSETS, &out);
                    #(
                        if let ::core::option::Option::Some(o) = out.get_mut(OFFSETS[#idx]..) {
                            #krate::Raw::encode_raw(&self.#fields, o);
                        }
                    )*
                }
            }
            impl #krate::NinoRead for #name {
                #krate::raw_read!();
            }
            const _: () = {
                const OFFSETS: [usize; #n] = #layout_fn().0;
                let _ = &OFFSETS;
                #checks
            };
        },
        Side::Write => quote! {
            impl #krate::NinoWrite for #name {
                #krate::raw_write!();
            }
        },
    }
}

// ------------------------------------------------------------------------------------------------- enums

fn expand_enum(
    input: &DeriveInput,
    data: &syn::DataEnum,
    opts: TypeOpts,
    krate: &syn::Path,
    side: Side,
) -> syn::Result<Tokens> {
    if opts.format.is_some() || opts.kind.is_some() || opts.layout.is_some() || opts.id.is_some() {
        return Err(Error::new(
            input.ident.span(),
            "an enum is a polymorphic slot: format, kind, layout and id go on its variants' types",
        ));
    }
    if !input.generics.params.is_empty() {
        return Err(Error::new(input.generics.span(), "a polymorphic enum is not generic"));
    }
    if data.variants.is_empty() {
        return Err(Error::new(input.ident.span(), "a polymorphic enum has at least one variant"));
    }
    let name = &input.ident;
    let mut ids = Vec::new();
    let mut variants = Vec::new();
    let mut inners = Vec::new();
    let mut boxed = Vec::new();
    for v in &data.variants {
        let ty = match &v.fields {
            Fields::Unnamed(u) if u.unnamed.len() == 1 => &u.unnamed[0].ty,
            _ => {
                return Err(Error::new(
                    v.ident.span(),
                    format!("variant `{}`: one unnamed field, the type it holds (`{}(Box<T>)`)", v.ident, v.ident),
                ))
            }
        };
        let (inner, is_box) = match segment(ty) {
            Some((s, Some(inner))) if s == "Box" => (inner, true),
            _ => (ty, false),
        };
        let mut id = None;
        for attr in v.attrs.iter().filter(|a| a.path().is_ident("nino")) {
            attr.parse_nested_meta(|meta| {
                if meta.path.is_ident("id") {
                    id = Some(parse_id(&meta)?);
                    Ok(())
                } else {
                    Err(meta.error("a variant takes only id"))
                }
            })?;
        }
        let body_trait = match side {
            Side::Read => quote!(#krate::NinoReadBody),
            Side::Write => quote!(#krate::NinoWriteBody),
        };
        ids.push(match id {
            Some(Id::Name(s)) => quote!(#krate::type_id(#s)),
            Some(Id::Value(v)) => quote!(#v),
            None => quote_spanned!(inner.span()=> <#inner as #body_trait>::TYPE_ID),
        });
        variants.push(&v.ident);
        inners.push(inner);
        boxed.push(is_box);
    }
    let names: Vec<String> = variants.iter().map(|v| v.to_string()).collect();
    let mut asserts = Vec::new();
    for (i, id) in ids.iter().enumerate() {
        let msg =
            format!("variant `{}`: its type has no type id (#[nino(id = ...)] on the type or the variant)", names[i]);
        asserts.push(quote!(assert!(#id != 0, #msg);));
        for (j, other) in ids.iter().enumerate().skip(i + 1) {
            let msg = format!("variants `{}` and `{}` have the same type id", names[i], names[j]);
            asserts.push(quote!(assert!(#id != #other, #msg);));
        }
    }
    let tokens = match side {
        Side::Read => {
            let reads = variants.iter().zip(&inners).zip(&boxed).zip(&ids).map(|(((v, inner), b), id)| {
                let make = if *b {
                    quote!(Self::#v(::std::boxed::Box::new(r.read_class::<#inner>()?)))
                } else {
                    quote!(Self::#v(r.read_class::<#inner>()?))
                };
                quote!(if id == #id { #make } else)
            });
            let bodies = variants.iter().zip(&boxed).map(|(v, b)| {
                if *b {
                    quote!(Self::#v(x) => &mut **x as &mut dyn ::core::any::Any,)
                } else {
                    quote!(Self::#v(x) => x as &mut dyn ::core::any::Any,)
                }
            });
            let reuses = variants.iter().zip(&boxed).zip(&ids).map(|((v, b), id)| {
                let x = if *b { quote!(&mut **x) } else { quote!(x) };
                quote! {
                    ::core::option::Option::Some(Self::#v(x)) if id == #id => {
                        r.read_class_into(#x)?;
                        true
                    }
                }
            });
            quote! {
                impl #krate::NinoRead for #name {
                    const MAY_DEFER: bool = true;
                    const MIN_SIZE: usize = 4;
                    fn read(r: &mut #krate::Reader<'_>) -> #krate::Result<Self> {
                        Self::read_option(r)?.ok_or_else(|| #krate::Error::of(#krate::ErrorKind::UnexpectedNull))
                    }
                    /// The type id (0 = null), then the body of that type: only the types of this enum.
                    fn read_option(r: &mut #krate::Reader<'_>) -> #krate::Result<::core::option::Option<Self>> {
                        let mut slot = ::core::option::Option::None;
                        Self::read_option_into(&mut slot, r)?;
                        ::core::result::Result::Ok(slot)
                    }
                    /// The object the slot holds is read into when the data holds its type, else replaced.
                    fn read_option_into(
                        slot: &mut ::core::option::Option<Self>,
                        r: &mut #krate::Reader<'_>,
                    ) -> #krate::Result<()> {
                        let id = r.i32()?;
                        if id == 0 {
                            *slot = ::core::option::Option::None;
                            return ::core::result::Result::Ok(());
                        }
                        let mark = r.defer_mark();
                        let reused = match slot {
                            #(#reuses)*
                            _ => false,
                        };
                        if !reused {
                            *slot = ::core::option::Option::Some(#(#reads)* {
                                return ::core::result::Result::Err(#krate::Error::new(#krate::ErrorKind::UnknownTypeId, id));
                            });
                        }
                        r.defer_trail(mark, #krate::Step::Field(|p| {
                            let v = p.downcast_mut::<Self>()?;
                            ::core::option::Option::Some(match v { #(#bodies)* })
                        }));
                        ::core::result::Result::Ok(())
                    }
                }
            }
        }
        Side::Write => {
            let writes = variants.iter().zip(&boxed).zip(&ids).map(|((v, b), id)| {
                let x = if *b { quote!(&**x) } else { quote!(x) };
                quote!(Self::#v(x) => { w.i32(#id); w.write_class(#x) })
            });
            quote! {
                impl #krate::NinoWrite for #name {
                    fn write<'a>(&'a self, w: &mut #krate::Writer<'a>) -> #krate::Result<()> {
                        match self { #(#writes)* }
                    }
                    fn write_option<'a>(
                        value: ::core::option::Option<&'a Self>,
                        w: &mut #krate::Writer<'a>,
                    ) -> #krate::Result<()> {
                        match value {
                            ::core::option::Option::Some(v) => v.write(w),
                            ::core::option::Option::None => {
                                w.i32(0);
                                ::core::result::Result::Ok(())
                            }
                        }
                    }
                }
            }
        }
    };
    Ok(quote! {
        #tokens
        const _: () = { #(#asserts)* };
    })
}
