#![cfg(target_os = "linux")]

use std::{env, fs, process::Command};
use sv2_server_identity::{
    decode_public_key, encode_public_key, generate_key, issue_certificate, protect_process,
    ServerIdentity,
};
use zeroize::Zeroizing;

fn field<'a>(output: &'a str, name: &str) -> &'a str {
    let prefix = format!("{name} = \"");
    output
        .lines()
        .find_map(|line| line.strip_prefix(&prefix)?.strip_suffix('"'))
        .expect("missing expected field in upstream output")
}

#[test]
#[ignore = "requires the pinned upstream sv2-certificate executable"]
fn upstream_issuer_and_inspector_accept_the_same_credentials() {
    protect_process().unwrap();
    let cli = env::var_os("MININGCORE_TEST_SV2_CERTIFICATE").expect("set the upstream CLI path");
    let offline = tempfile::tempdir().unwrap();
    let online = tempfile::tempdir().unwrap();
    let signer = offline.path().join("authority");
    let authority = generate_key(&signer).unwrap();
    let server_key = online.path().join("static");
    let server = generate_key(&server_key).unwrap();
    let local_cert = online.path().join("local-cert");
    issue_certificate(&signer, server, 100, 200, &local_cert).unwrap();
    let public = bs58::encode(fs::read(&local_cert).unwrap())
        .with_check()
        .into_string();
    let inspected = Command::new(&cli)
        .env_clear()
        .args(["inspect-certificate", &public])
        .output()
        .unwrap();
    assert!(inspected.status.success());
    let info = std::str::from_utf8(&inspected.stdout).unwrap();
    assert!(info.lines().any(|line| line == "version = 0"));
    assert!(info
        .lines()
        .any(|line| line.starts_with("valid_from = 100 ")));
    assert!(info
        .lines()
        .any(|line| line.starts_with("not_valid_after = 200 ")));

    // Only the offline reference issuer receives the disposable signing key.
    let secret = Zeroizing::new(fs::read(&signer).unwrap());
    let encoded = Zeroizing::new(bs58::encode(secret.as_slice()).with_check().into_string());
    let result = Command::new(&cli)
        .env_clear()
        .env("SV2_AUTHORITY_SECRET_KEY", &*encoded)
        .args([
            "issue-certificate",
            "--valid-from",
            "100",
            "--valid-for",
            "100",
        ])
        .output()
        .unwrap();
    let output = Zeroizing::new(result.stdout);
    assert!(result.status.success(), "offline upstream issuance failed");
    drop(secret);
    drop(encoded);
    drop(offline);
    let fields = std::str::from_utf8(&output).unwrap();
    let pin = decode_public_key(field(fields, "authority_public_key")).unwrap();
    assert_eq!(encode_public_key(pin), encode_public_key(authority));
    let bytes = Zeroizing::new(
        bs58::decode(field(fields, "static_private_key"))
            .with_check(None)
            .into_vec()
            .unwrap(),
    );
    let cert = bs58::decode(field(fields, "certificate"))
        .with_check(None)
        .into_vec()
        .unwrap();
    assert_eq!(bytes.len(), 32);
    assert_eq!(cert.len(), 74);
    // Reuse a 0600 file in the disposable online directory for the imported server key.
    fs::write(&server_key, bytes.as_slice()).unwrap();
    fs::write(&local_cert, cert).unwrap();
    let identity = ServerIdentity::load(&server_key, &local_cert, pin, 150).unwrap();
    assert!(identity.responder(150).is_ok());
    assert!(identity.responder(201).is_err());
    assert!(ServerIdentity::load(&server_key, &local_cert, server, 150).is_err());
}
