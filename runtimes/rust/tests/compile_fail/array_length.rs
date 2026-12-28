#[derive(nino::NinoRead, nino::NinoWrite, Default)]
#[nino(layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x00000001; deferrable=false; members=raw(16){A:int@0:raw(4),B:int@4:raw(4)*3}")]
struct Raw {
    a: i32,
    b: [i32; 2],
}

#[derive(nino::NinoRead, nino::NinoWrite, Default)]
#[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x00000001; members=X:int:raw(4)*3;Y:string:string")]
struct Class {
    x: [i32; 4],
    y: Option<String>,
}
fn main() {}
