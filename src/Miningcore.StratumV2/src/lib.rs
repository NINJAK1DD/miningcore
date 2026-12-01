#![forbid(unsafe_code)]

pub mod transport;

pub type Result<T> = std::result::Result<T, &'static str>;
