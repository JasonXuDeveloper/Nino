#[derive(nino::NinoRead, nino::NinoWrite)]
#[nino(
    layout = "format=Positional; header=None; trackReferences=false; raw=true; id=0x00000001; deferrable=false; members=raw(8){Value:Nino.Core.NinoNullable<int>@0:raw(8){hasValue:bool@0:raw(1),value:int@4:raw(4)}}"
)]
struct OldPackedNullable {
    value: nino::NinoNullable<i32>,
}

fn main() {}
