// SPDX-License-Identifier: AGPL-3.0-only

namespace Tera.Crypto;

/// <summary>
/// Holds the pair of directional <see cref="TeraCryptor"/> instances derived from the
/// 4x128-byte TERA TCP handshake.
/// </summary>
public sealed class TeraSessionCrypto
{
    public TeraCryptor Encryptor { get; }
    public TeraCryptor Decryptor { get; }

    private TeraSessionCrypto(TeraCryptor encryptor, TeraCryptor decryptor)
    {
        Encryptor = encryptor;
        Decryptor = decryptor;
    }

    /// <summary>
    /// Creates a server-side crypto session (decrypts client->server, encrypts server->client).
    /// </summary>
    public static TeraSessionCrypto CreateServer(
        ReadOnlySpan<byte> clientKey1,
        ReadOnlySpan<byte> clientKey2,
        ReadOnlySpan<byte> serverKey1,
        ReadOnlySpan<byte> serverKey2)
    {
        DerivePair(clientKey1, clientKey2, serverKey1, serverKey2, out var clientToServer, out var serverToClient);
        return new TeraSessionCrypto(encryptor: serverToClient, decryptor: clientToServer);
    }

    /// <summary>
    /// Creates a client-side crypto session (encrypts client->server, decrypts server->client).
    /// </summary>
    public static TeraSessionCrypto CreateClient(
        ReadOnlySpan<byte> clientKey1,
        ReadOnlySpan<byte> clientKey2,
        ReadOnlySpan<byte> serverKey1,
        ReadOnlySpan<byte> serverKey2)
    {
        DerivePair(clientKey1, clientKey2, serverKey1, serverKey2, out var clientToServer, out var serverToClient);
        return new TeraSessionCrypto(encryptor: clientToServer, decryptor: serverToClient);
    }

    public void Encrypt(Span<byte> data) => Encryptor.Apply(data);

    public void Decrypt(Span<byte> data) => Decryptor.Apply(data);

    private static void DerivePair(
        ReadOnlySpan<byte> clientKey1,
        ReadOnlySpan<byte> clientKey2,
        ReadOnlySpan<byte> serverKey1,
        ReadOnlySpan<byte> serverKey2,
        out TeraCryptor clientToServer,
        out TeraCryptor serverToClient)
    {
        Span<byte> tmp1 = stackalloc byte[KeyUtils.KeySize];
        Span<byte> tmp2 = stackalloc byte[KeyUtils.KeySize];
        Span<byte> c2sKey = stackalloc byte[KeyUtils.KeySize];

        // c2sKey = ShiftRight(serverKey1, 67) ^ clientKey1 ^ ShiftLeft(clientKey2, 29)
        KeyUtils.ShiftKey(serverKey1, tmp1, 67, shiftRight: true);
        KeyUtils.XorKey(tmp1, clientKey1, tmp2);
        KeyUtils.ShiftKey(clientKey2, tmp1, 29, shiftRight: false);
        KeyUtils.XorKey(tmp1, tmp2, c2sKey);

        clientToServer = new TeraCryptor(c2sKey);

        // s2cKey = clientToServer.Apply(ShiftRight(serverKey2, 41))
        KeyUtils.ShiftKey(serverKey2, tmp1, 41, shiftRight: true);
        clientToServer.Apply(tmp1);

        serverToClient = new TeraCryptor(tmp1);
    }
}
