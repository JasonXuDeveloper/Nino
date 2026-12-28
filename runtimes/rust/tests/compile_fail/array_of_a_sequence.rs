#[derive(nino::NinoRead, nino::NinoWrite, Default)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x00000001; members=X:int[]:seq(raw(4))")]
struct S {
    x: [i32; 4],
}
fn main() {}
