macro_rules! holder {
    ($name:ident, $ty:ty) => {
        #[derive(nino::NinoRead, nino::NinoWrite, Default)]
        #[nino(layout = "format=Positional; header=Presence; trackReferences=false; raw=false; id=0x00000001; members=X:long:raw(8)")]
        struct $name {
            x: $ty,
        }
    };
}
holder!(S, i32);
fn main() {}
