#![cfg(unix)]

use std::fs;
use std::os::unix::fs::{symlink, PermissionsExt};
use sv2_server_identity::{
    decode_public_key, encode_public_key, generate_key, issue_certificate, ServerIdentity,
};

#[test]
fn offline_signer_and_online_identity_have_disjoint_secrets() {
    let signer = tempfile::tempdir().unwrap();
    let online = tempfile::tempdir().unwrap();
    let authority_key = signer.path().join("authority");
    let server_key = online.path().join("server");
    let certificate = online.path().join("certificate");
    let authority = generate_key(&authority_key).unwrap();
    let server = generate_key(&server_key).unwrap();
    issue_certificate(&authority_key, server, 10, 20, &certificate).unwrap();
    drop(signer);
    let pin = decode_public_key(&encode_public_key(authority)).unwrap();
    let identity = ServerIdentity::load(&server_key, &certificate, pin, 10).unwrap();
    assert_eq!(identity.expires_at(), 20);
    assert!(identity.responder(9).is_err());
    assert!(identity.responder(10).is_ok());
    assert!(identity.responder(20).is_ok());
    assert!(identity.responder(21).is_err());
    assert!(ServerIdentity::load(&server_key, &certificate, server, 15).is_err());
}

#[test]
fn credentials_require_exact_type_length_permissions_and_signature() {
    let dir = tempfile::tempdir().unwrap();
    let authority_key = dir.path().join("authority");
    let server_key = dir.path().join("server");
    let cert = dir.path().join("cert");
    let authority = generate_key(&authority_key).unwrap();
    let server = generate_key(&server_key).unwrap();
    assert_eq!(
        fs::metadata(&server_key).unwrap().permissions().mode() & 0o777,
        0o600
    );
    assert!(generate_key(&server_key).is_err());
    assert!(issue_certificate(&authority_key, server, 10, 10, &cert).is_err());
    issue_certificate(&authority_key, server, 10, 20, &cert).unwrap();
    assert!(issue_certificate(&authority_key, server, 15, 30, &cert).is_err());
    assert!(ServerIdentity::load(&authority_key, &cert, authority, 15).is_err());
    let link = dir.path().join("link");
    symlink(&server_key, &link).unwrap();
    assert!(ServerIdentity::load(&link, &cert, authority, 15).is_err());
    fs::set_permissions(&server_key, fs::Permissions::from_mode(0o644)).unwrap();
    assert!(ServerIdentity::load(&server_key, &cert, authority, 15).is_err());
    fs::set_permissions(&server_key, fs::Permissions::from_mode(0o400)).unwrap();
    assert!(ServerIdentity::load(&server_key, &cert, authority, 15).is_ok());
    assert!(ServerIdentity::load(&server_key, &cert, authority, 9).is_err());
    assert!(ServerIdentity::load(&server_key, &cert, authority, 21).is_err());
    let original = fs::read(&cert).unwrap();
    let mut unknown_version = original.clone();
    unknown_version[0] = 1;
    fs::write(&cert, &unknown_version).unwrap();
    assert!(ServerIdentity::load(&server_key, &cert, authority, 15).is_err());
    let mut changed = original.clone();
    changed[20] ^= 1;
    for bytes in [&original[..73], &changed, &[0; 75][..]] {
        fs::write(&cert, bytes).unwrap();
        assert!(ServerIdentity::load(&server_key, &cert, authority, 15).is_err());
    }
}

#[test]
fn spec_authority_encoding_round_trips() {
    let key = [
        118, 99, 112, 0, 151, 156, 28, 17, 175, 12, 48, 11, 205, 140, 127, 228, 134, 16, 252, 233,
        185, 193, 30, 61, 174, 227, 90, 224, 176, 138, 116, 85,
    ];
    let encoded = "9bXiEd8boQVhq7WddEcERUL5tyyJVFYdU8th3HfbNXK3Yw6GRXh";
    assert_eq!(decode_public_key(encoded).unwrap().serialize(), key);
    assert_eq!(
        encode_public_key(decode_public_key(encoded).unwrap()),
        encoded
    );
    assert!(decode_public_key("wrong").is_err());
}
