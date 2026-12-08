using System.IO;
using System.Runtime.InteropServices;

namespace BadWolfAudioBot;

internal static class NativeVoiceDependencies
{
    // Use the actual application directory, not the current working directory.
    public static void Validate(string directory)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Discord voice requires Windows x64.");
        ValidateLibrary(directory, "opus.dll", "opus_encoder_create", "opus_encoder_destroy", "opus_encode", "opus_encoder_ctl",
            "opus_decoder_create", "opus_decoder_destroy", "opus_decode", "opus_decoder_ctl");
        ValidateLibrary(directory, "libsodium.dll", "crypto_aead_xchacha20poly1305_ietf_encrypt", "crypto_aead_xchacha20poly1305_ietf_decrypt");
        ValidateLibrary(directory, "libdave.dll", "daveMaxSupportedProtocolVersion", "daveSessionCreate", "daveSessionDestroy",
            "daveSessionInit", "daveSessionProcessProposals", "daveSessionProcessWelcome", "daveEncryptorCreate", "daveEncryptorEncrypt", "daveDecryptorCreate", "daveDecryptorDecrypt");
    }

    private static void ValidateLibrary(string directory, string name, params string[] exports)
    {
        string path = Path.GetFullPath(Path.Combine(directory, name));
        if (!File.Exists(path))
            throw new InvalidOperationException($"Required Discord voice library {name} is missing from {directory}. Restore NuGet packages and rebuild BadWolfAudioBot.");
        nint handle = 0;
        try
        {
            handle = NativeLibrary.Load(path);
            // libdave 1.3 changes existing function signatures without renaming them.
            // Merely finding the old exports is insufficient to validate the ABI.
            if (name == "libdave.dll" &&
                (NativeLibrary.TryGetExport(handle, "daveSessionAddRecognizedUser", out _) ||
                 NativeLibrary.TryGetExport(handle, "daveSessionRemoveRecognizedUser", out _)))
                throw new InvalidOperationException("Incompatible libdave.dll (1.3 ABI). BadWolfAudioBot requires libdave 1.2.2 with the current Discord.Net.Dave package. Rebuild the solution.");
            foreach (string export in exports)
                _ = NativeLibrary.GetExport(handle, export);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException($"Unable to use {name}: {ex.Message}. Rebuild for Windows x64 and check the Microsoft Visual C++ x64 Redistributable.", ex);
        }
        finally
        {
            if (handle != 0) NativeLibrary.Free(handle);
        }
    }
}
