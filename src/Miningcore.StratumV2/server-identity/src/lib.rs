#![forbid(unsafe_code)]

//! SV2 server identity and offline certificate issuance. All public keys are x-only.

use noise_sv2::{Responder, SignatureNoiseMessage, SIGNATURE_NOISE_MESSAGE_SIZE};
use secp256k1::{rand, Keypair, Secp256k1, SecretKey, XOnlyPublicKey};
use std::fs::File;
use std::io::{Read, Write};
use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};
use zeroize::Zeroizing;

pub type Result<T> = std::result::Result<T, &'static str>;

/// Call in each credential-handling executable before parsing or loading secrets.
pub fn protect_process() -> Result<()> {
    #[cfg(target_os = "linux")]
    {
        use rustix::process::{set_dumpable_behavior, DumpableBehavior};
        set_dumpable_behavior(DumpableBehavior::NotDumpable)
            .map_err(|_| "cannot disable process dumps")
    }
    #[cfg(not(target_os = "linux"))]
    Err("credential storage on this platform has not been qualified")
}

pub fn unix_time() -> Result<u32> {
    let elapsed = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|_| "invalid clock")?;
    elapsed
        .as_secs()
        .try_into()
        .map_err(|_| "clock outside SV2 timestamp range")
}

pub fn decode_public_key(value: &str) -> Result<XOnlyPublicKey> {
    if value.len() > 64 {
        return Err("invalid authority public key");
    }
    let bytes = bs58::decode(value)
        .with_check(None)
        .into_vec()
        .map_err(|_| "invalid authority public key")?;
    if bytes.len() != 34 || bytes[..2] != [1, 0] {
        return Err("unsupported authority key encoding");
    }
    XOnlyPublicKey::from_slice(&bytes[2..]).map_err(|_| "invalid authority public key")
}

pub fn encode_public_key(key: XOnlyPublicKey) -> String {
    let mut bytes = [0; 34];
    bytes[0] = 1;
    bytes[2..].copy_from_slice(&key.serialize());
    bs58::encode(bytes).with_check().into_string()
}

fn write_new(path: &Path, data: &[u8]) -> Result<()> {
    let parent = path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    let mut tmp =
        tempfile::NamedTempFile::new_in(parent).map_err(|_| "cannot create credential file")?;
    tmp.write_all(data)
        .and_then(|_| tmp.as_file().sync_all())
        .map_err(|_| "cannot persist credential")?;
    tmp.persist_noclobber(path)
        .map_err(|_| "cannot install credential at a new path")?;
    File::open(parent)
        .and_then(|dir| dir.sync_all())
        .map_err(|_| "cannot sync credential directory")
}

#[cfg(unix)]
fn open_credential(path: &Path, private: bool) -> Result<File> {
    use rustix::fs::OFlags;
    use std::os::unix::fs::{MetadataExt, OpenOptionsExt};

    let flags = OFlags::NOFOLLOW | OFlags::NONBLOCK;
    let file = File::options()
        .read(true)
        .custom_flags(flags.bits() as i32)
        .open(path)
        .map_err(|_| "cannot open credential")?;
    let meta = file.metadata().map_err(|_| "cannot inspect credential")?;
    let owned = meta.uid() == rustix::process::geteuid().as_raw();
    let allowed_owner = owned || (!private && meta.uid() == 0);
    let forbidden = if private { 0o077 } else { 0o022 };
    if !meta.is_file() || !allowed_owner || meta.mode() & forbidden != 0 {
        return Err("invalid credential file type, owner or permissions");
    }
    Ok(file)
}

#[cfg(not(unix))]
fn open_credential(_: &Path, _: bool) -> Result<File> {
    Err("credential storage on this platform has not been qualified")
}

fn read_exact_file(file: &mut File, bytes: &mut [u8]) -> Result<()> {
    file.read_exact(bytes)
        .map_err(|_| "invalid credential length")?;
    match file.read(&mut [0]) {
        Ok(0) => Ok(()),
        _ => Err("invalid credential length"),
    }
}

struct PrivateKey(Keypair);

impl Drop for PrivateKey {
    fn drop(&mut self) {
        self.0.non_secure_erase();
    }
}

impl PrivateKey {
    fn load(path: &Path) -> Result<Self> {
        let mut bytes = Zeroizing::new([0; 32]);
        read_exact_file(&mut open_credential(path, true)?, &mut *bytes)?;
        let mut secret = SecretKey::from_slice(&*bytes).map_err(|_| "invalid private key")?;
        let key = Keypair::from_secret_key(&Secp256k1::new(), &secret);
        secret.non_secure_erase();
        Ok(Self(key))
    }
}

/// Generate either role's key on the host that will keep it. Return only the public key.
pub fn generate_key(path: &Path) -> Result<XOnlyPublicKey> {
    if !cfg!(unix) {
        return Err("credential storage on this platform has not been qualified");
    }
    let key = PrivateKey(Keypair::new(&Secp256k1::new(), &mut rand::thread_rng()));
    let secret = Zeroizing::new(key.0.secret_bytes());
    write_new(path, &*secret)?;
    Ok(key.0.x_only_public_key().0)
}

/// Offline command. The signer needs only the public half of the server key.
pub fn issue_certificate(
    authority_file: &Path,
    server_public: XOnlyPublicKey,
    valid_from: u32,
    not_valid_after: u32,
    output: &Path,
) -> Result<()> {
    if valid_from >= not_valid_after {
        return Err("invalid certificate validity interval");
    }
    let authority = PrivateKey::load(authority_file)?;
    let cert =
        SignatureNoiseMessage::sign(valid_from, not_valid_after, &server_public, &authority.0);
    let bytes: [u8; SIGNATURE_NOISE_MESSAGE_SIZE] = cert.into();
    write_new(output, &bytes)
}

/// Online process. Only this identity type constructs session responders.
pub struct ServerIdentity {
    key: PrivateKey,
    certificate: SignatureNoiseMessage,
}

impl ServerIdentity {
    pub fn load(
        key: &Path,
        certificate: &Path,
        authority: XOnlyPublicKey,
        now: u32,
    ) -> Result<Self> {
        let key = PrivateKey::load(key)?;
        let mut bytes = [0; SIGNATURE_NOISE_MESSAGE_SIZE];
        read_exact_file(&mut open_credential(certificate, false)?, &mut bytes)?;
        Self::from_parts(key.0, bytes, authority, now)
    }

    /// Construct a verified identity from an externally provisioned server key and
    /// the specification's exact 74-byte SIGNATURE_NOISE_MESSAGE.
    pub fn from_parts(
        key: Keypair,
        certificate: [u8; SIGNATURE_NOISE_MESSAGE_SIZE],
        authority: XOnlyPublicKey,
        now: u32,
    ) -> Result<Self> {
        let identity = Self {
            key: PrivateKey(key),
            certificate: certificate.into(),
        };
        identity.check_time(now)?;
        if !identity.certificate.verify_with_now(
            &identity.key.0.x_only_public_key().0,
            &authority,
            now,
        ) {
            return Err("invalid server certificate");
        }
        Ok(identity)
    }

    pub fn check_time(&self, now: u32) -> Result<()> {
        // Require strict local validity for issuance of new sessions even when a client
        // tolerates a small clock difference during verification.
        if self.certificate.valid_from >= self.certificate.not_valid_after
            || now < self.certificate.valid_from
            || now > self.certificate.not_valid_after
        {
            return Err("server certificate outside validity interval");
        }
        Ok(())
    }

    pub fn responder(&self, now: u32) -> Result<Box<Responder>> {
        self.check_time(now)?;
        Ok(Responder::from_certificate(self.key.0, self.certificate))
    }

    pub fn expires_at(&self) -> u32 {
        self.certificate.not_valid_after
    }
}
