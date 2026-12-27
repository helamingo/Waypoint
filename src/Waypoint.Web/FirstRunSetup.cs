using System.Security.Cryptography;
using System.Text;

namespace Waypoint.Web;

/// <summary>
/// A one-time code for creating the first administrator in the browser when no administrator exists. The code is kept
/// only in the running process and printed to the panel's console at startup; it is never written to the data folder,
/// logs or audit trail. The page accepts it once, with the login throttle covering wrong guesses.
/// </summary>
public sealed class FirstRunSetup
{
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    int _claimed;

    public string Code { get; }

    public FirstRunSetup()
    {
        var characters = new char[10];
        for (int i = 0; i < characters.Length; i++) characters[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        Code = $"{new string(characters, 0, 5)}-{new string(characters, 5, 5)}";
    }

    public bool Matches(string? entered)
    {
        if (string.IsNullOrWhiteSpace(entered)) return false;
        string expected = Normalize(Code);
        string actual = Normalize(entered);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(actual));
    }

    /// <summary>True for exactly one caller: the setup POST that creates the first administrator.</summary>
    public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

    /// <summary>Gives the claim back when saving the first administrator failed, so setup can be retried with the same code.</summary>
    public void ReleaseClaim() => Interlocked.Exchange(ref _claimed, 0);

    public bool Claimed => Volatile.Read(ref _claimed) != 0;

    static string Normalize(string text) =>
        new string(text.Where(c => c is not ('-' or ' ' or '\t' or '\r' or '\n') && c <= 0x7F).ToArray()).ToUpperInvariant();
}
