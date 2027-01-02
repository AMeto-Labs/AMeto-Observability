//! Files of the C# server the bench brings with it.

/// A log segment written by v1.1.2 as node 7, to be sent as a peer sends one.
pub fn peer_segment() -> Vec<u8> {
    crate::http::gunzip(include_bytes!("../assets/peer-segment.gz")).expect("the asset is a gzip file")
}
