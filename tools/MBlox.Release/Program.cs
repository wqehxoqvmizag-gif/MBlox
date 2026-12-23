using System.Diagnostics;
using System.Security.Cryptography;
using MBlox.Core.Updates;

if (args is not ["init" or "prepare" or "backup" or "sign", var repository])
    throw new ArgumentException("Expected init, prepare, backup or sign followed by repository root.");

string pub = Path.Combine(repository, "installer", "MB-update.pub");
string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".mblox-release");
string secret = Path.Combine(home, "signing.pem");
string local = Path.Combine(home, "signing.dpapi");
var version = typeof(ReleasePackage).Assembly.GetName().Version!;
using var key = RSA.Create(3072);

if (args[0] == "init")
{
    if (File.Exists(pub) || File.Exists(secret) || File.Exists(local))
        throw new InvalidOperationException("Key already exists. Restore the matching key pair from backup.");
    SaveEncryptedKey(secret, key);
    WriteNew(pub, key.ExportSubjectPublicKeyInfo());
    Console.WriteLine($"Keep a private backup of {secret}. Commit ONLY {pub}.");
    return;
}

if (File.Exists(local))
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    var bytes = ProtectedData.Unprotect(File.ReadAllBytes(local), null, DataProtectionScope.CurrentUser);
    try { key.ImportPkcs8PrivateKey(bytes, out _); }
    finally { CryptographicOperations.ZeroMemory(bytes); }
}
else if (File.Exists(secret))
{
    key.ImportFromEncryptedPem(File.ReadAllText(secret), Password("Signing password: "));
}
else if (args[0] == "prepare" && !File.Exists(pub) && version == new Version(0, 4, 0, 0))
{
    // Only the first release can bootstrap a new key. Never rotate it on a fresh checkout.
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    var bytes = key.ExportPkcs8PrivateKey();
    try { WriteNew(local, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser)); }
    finally { CryptographicOperations.ZeroMemory(bytes); }
    Console.WriteLine("Created a signing key protected by your Windows account. Back it up with -BackupSigningKey.");
}
else throw new InvalidOperationException("Missing signing key. Restore your encrypted signing.pem backup.");

var publicKey = key.ExportSubjectPublicKeyInfo();
if (args[0] == "prepare" && !File.Exists(pub)) WriteNew(pub, publicKey);
if (!publicKey.SequenceEqual(File.ReadAllBytes(pub)))
    throw new CryptographicException("Wrong signing key. Do not publish.");
if (args[0] == "prepare") return;
if (args[0] == "backup")
{
    if (File.Exists(secret)) throw new IOException($"An encrypted key already exists at {secret}.");
    SaveEncryptedKey(secret, key);
    Console.WriteLine($"Keep a private copy of {secret} and its password separately.");
    return;
}

var setup = Path.Combine(repository, ReleasePackage.FileName);
var file = FileVersionInfo.GetVersionInfo(setup);
if (new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart, file.FilePrivatePart) != version)
    throw new InvalidDataException("Setup version does not match Directory.Build.props.");
using var input = File.OpenRead(setup);
var data = ReleasePackage.SignedBytes(version, SHA256.HashData(input));
var signature = key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
using var check = RSA.Create();
check.ImportSubjectPublicKeyInfo(File.ReadAllBytes(pub), out _);
if (!check.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
    throw new CryptographicException("Signature verification failed.");
File.WriteAllBytes(setup + ".sig", signature);
Console.WriteLine($"Signed and verified v{version.ToString(3)} with {ReleasePackage.FileName} and {ReleasePackage.FileName}.sig");

static void WriteNew(string path, byte[] bytes)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
    output.Write(bytes);
}

static void SaveEncryptedKey(string path, RSA key)
{
    var password = Password("New signing password (12+ characters): ");
    if (password.Length < 12 || password != Password("Confirm password: "))
        throw new InvalidOperationException("Passwords must match and contain at least 12 characters.");
    var pem = key.ExportEncryptedPkcs8PrivateKeyPem(password,
        new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600000));
    WriteNew(path, System.Text.Encoding.ASCII.GetBytes(pem));
}

static string Password(string prompt)
{
    Console.Write(prompt);
    var value = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return value.ToString(); }
        if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
        else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
    }
}
