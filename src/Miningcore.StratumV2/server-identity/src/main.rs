#![forbid(unsafe_code)]

use secp256k1::XOnlyPublicKey;
use std::path::Path;
use std::process::ExitCode;
use sv2_server_identity::{
    decode_public_key, encode_public_key, generate_key, issue_certificate, unix_time,
    ServerIdentity,
};

fn run(args: &[String]) -> sv2_server_identity::Result<()> {
    sv2_server_identity::protect_process()?;
    match args {
        [cmd, output] if cmd == "generate" => {
            let public = generate_key(Path::new(output))?;
            println!("Public key: {public}");
            println!("SV2 authority encoding: {}", encode_public_key(public));
        }
        [cmd, authority, server, from, until, output] if cmd == "issue" => {
            let server = server.parse::<XOnlyPublicKey>().map_err(|_| "invalid server public key")?;
            issue_certificate(
                Path::new(authority), server,
                from.parse().map_err(|_| "invalid start timestamp")?,
                until.parse().map_err(|_| "invalid expiry timestamp")?,
                Path::new(output),
            )?;
        }
        [cmd, server, certificate, authority] if cmd == "verify" => {
            let identity = ServerIdentity::load(
                Path::new(server), Path::new(certificate), decode_public_key(authority)?, unix_time()?,
            )?;
            println!("Verified server certificate, expiry {}", identity.expires_at());
        }
        _ => return Err(
            "usage: sv2-cert generate NEW_KEY | issue AUTHORITY_KEY SERVER_PUBLIC_HEX FROM_UNIX UNTIL_UNIX NEW_CERT | verify SERVER_KEY CERT AUTHORITY_BASE58CHECK"
        ),
    }
    Ok(())
}

fn main() -> ExitCode {
    match run(&std::env::args().skip(1).collect::<Vec<_>>()) {
        Ok(()) => ExitCode::SUCCESS,
        Err(message) => {
            eprintln!("{message}");
            ExitCode::FAILURE
        }
    }
}
