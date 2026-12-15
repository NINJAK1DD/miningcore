//! Cross-version custody contract. Only the issuer owns the authority secret.
use noise_sv2::{Error, Initiator, NoiseEngine};
use offline_noise::{Responder, SignatureNoiseMessage};
use secp256k1::{rand, Keypair, Secp256k1, XOnlyPublicKey};

const NOW: u32 = 1_800_000_000;

fn issue(server: &Keypair) -> (XOnlyPublicKey, SignatureNoiseMessage) {
    let authority = Keypair::new(&Secp256k1::new(), &mut rand::thread_rng());
    let certificate = SignatureNoiseMessage::sign(
        NOW - 60,
        NOW + 60,
        &server.x_only_public_key().0,
        &authority,
    );
    (authority.x_only_public_key().0, certificate)
}

fn connect(
    authority: XOnlyPublicKey,
    server: Keypair,
    certificate: SignatureNoiseMessage,
    now: u32,
) -> Result<(NoiseEngine, offline_noise::NoiseEngine), Error> {
    let mut initiator = Initiator::new(Some(authority));
    let responder = Responder::from_certificate(server, certificate);
    let (reply, session) = responder.step_1(initiator.step_0()?)?;
    Ok((initiator.step_2_with_now(reply, now)?, session))
}

#[test]
fn released_client_accepts_offline_certificate_and_fresh_session_keys() {
    let server = Keypair::new(&Secp256k1::new(), &mut rand::thread_rng());
    let (authority, certificate) = issue(&server);
    let mut ciphertexts = Vec::new();
    for _ in 0..2 {
        let (mut client, mut peer) = connect(authority, server, certificate, NOW).unwrap();
        let response = [0, 0, 1, 6, 0, 0];
        let mut header = response.to_vec();
        peer.encrypt(&mut header).unwrap();
        assert_eq!(header.len(), 22);
        ciphertexts.push(header.clone());
        client.decrypt(&mut header).unwrap();
        assert_eq!(header, response);

        let mut request = vec![2, 0, 0, 0, 0, 0];
        client.encrypt(&mut request).unwrap();
        peer.decrypt(&mut request).unwrap();
        assert_eq!(request, [2, 0, 0, 0, 0, 0]);
    }
    assert_ne!(ciphertexts[0], ciphertexts[1]);
}

#[test]
fn released_client_rejects_mismatched_keys_invalid_version_and_out_of_window() {
    let server = Keypair::new(&Secp256k1::new(), &mut rand::thread_rng());
    let other = Keypair::new(&Secp256k1::new(), &mut rand::thread_rng());
    let (authority, certificate) = issue(&server);
    let mut unknown_version = certificate;
    unknown_version.version = 1;
    let mut bad_signature = certificate;
    bad_signature.signature[0] ^= 1;
    // The pinned client allows ten seconds of clock leeway at each boundary.
    for (trusted, online_key, cert, now) in [
        (other.x_only_public_key().0, server, certificate, NOW),
        (authority, other, certificate, NOW),
        (authority, server, unknown_version, NOW),
        (authority, server, bad_signature, NOW),
        (authority, server, certificate, NOW - 71),
        (authority, server, certificate, NOW + 71),
    ] {
        assert!(matches!(
            connect(trusted, online_key, cert, now),
            Err(Error::InvalidCertificate(_))
        ));
    }
}
