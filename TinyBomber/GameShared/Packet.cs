using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GameShared
{
    public class Packet : IDisposable
    {
        private const int InitialCapacity = 128;
        private const int AesBlockSize = 16;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        [ThreadStatic]
        private static ThreadCrypto? threadCrypto;

        private sealed class ThreadCrypto
        {
            public readonly RandomNumberGenerator Rng;
            public readonly HMACSHA256 Hmac;
            public readonly Aes Aes;
            public readonly ICryptoTransform EcbEncryptor;
            public readonly ICryptoTransform EcbDecryptor;
            public readonly byte[] Iv;

            public ThreadCrypto()
            {
                Rng = RandomNumberGenerator.Create();
                Hmac = new HMACSHA256(Constants.ENCRYPTION_KEY);
                Aes = Aes.Create();
                Aes.Key = Constants.ENCRYPTION_KEY;
                Aes.Mode = CipherMode.ECB;
                Aes.Padding = PaddingMode.None;
                EcbEncryptor = Aes.CreateEncryptor();
                EcbDecryptor = Aes.CreateDecryptor();
                Iv = new byte[Constants.AES_IV_SIZE];
            }

            public static ThreadCrypto Instance => threadCrypto ??= new ThreadCrypto();
        }

        private byte[] buffer;
        private int length;
        private int readPos;

        public Packet()
        {
            buffer = ArrayPool<byte>.Shared.Rent(InitialCapacity);
            length = 0;
            readPos = 0;
        }

        public Packet(int _id)
        {
            buffer = ArrayPool<byte>.Shared.Rent(InitialCapacity);
            length = 0;
            readPos = 0;
            Write(_id);
        }

        public Packet(byte[] _data)
        {
            int cap = _data != null && _data.Length > InitialCapacity ? _data.Length : InitialCapacity;
            buffer = ArrayPool<byte>.Shared.Rent(cap);
            length = 0;
            readPos = 0;
            SetBytes(_data!);
        }

        private void EnsureCapacity(int required)
        {
            if (required <= buffer.Length) return;
            int newSize = buffer.Length * 2;
            if (newSize < required) newSize = required;
            byte[] next = ArrayPool<byte>.Shared.Rent(newSize);
            if (length > 0) Buffer.BlockCopy(buffer, 0, next, 0, length);
            ArrayPool<byte>.Shared.Return(buffer, clearArray: false);
            buffer = next;
        }

        public void SetBytes(byte[] _data)
        {
            Write(_data);
        }

        public void WriteLength()
        {
            InsertInt(length);
        }

        public void InsertInt(int _value)
        {
            EnsureCapacity(length + sizeof(int));
            if (length > 0) Buffer.BlockCopy(buffer, 0, buffer, sizeof(int), length);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, sizeof(int)), _value);
            length += sizeof(int);
        }

        public byte[] ToArray()
        {
            byte[] result = new byte[length];
            if (length > 0) Buffer.BlockCopy(buffer, 0, result, 0, length);
            return result;
        }

        public int Length()
        {
            return length;
        }

        public int UnreadLength()
        {
            return length - readPos;
        }

        public void Reset(bool _shouldReset = true)
        {
            if (_shouldReset)
            {
                length = 0;
                readPos = 0;
            }
            else
            {
                readPos -= 4;
            }
        }

        public void Write(byte _value)
        {
            EnsureCapacity(length + 1);
            buffer[length++] = _value;
        }

        public void Write(byte[] _value)
        {
            if (_value == null) throw new ArgumentNullException(nameof(_value));
            if (_value.Length == 0) return;
            EnsureCapacity(length + _value.Length);
            Buffer.BlockCopy(_value, 0, buffer, length, _value.Length);
            length += _value.Length;
        }

        public void Write(short _value)
        {
            EnsureCapacity(length + sizeof(short));
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(length, sizeof(short)), _value);
            length += sizeof(short);
        }

        public void Write(int _value)
        {
            EnsureCapacity(length + sizeof(int));
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(length, sizeof(int)), _value);
            length += sizeof(int);
        }

        public void Write(uint _value)
        {
            EnsureCapacity(length + sizeof(uint));
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(length, sizeof(uint)), _value);
            length += sizeof(uint);
        }

        public void Write(long _value)
        {
            EnsureCapacity(length + sizeof(long));
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(length, sizeof(long)), _value);
            length += sizeof(long);
        }

        public void Write(float _value)
        {
            EnsureCapacity(length + sizeof(float));
            BinaryPrimitives.WriteInt32LittleEndian(
                buffer.AsSpan(length, sizeof(float)),
                BitConverter.SingleToInt32Bits(_value));
            length += sizeof(float);
        }

        public void Write(bool _value)
        {
            EnsureCapacity(length + 1);
            buffer[length++] = _value ? (byte)1 : (byte)0;
        }

        public void Write(string _value)
        {
            int byteCount = StrictUtf8.GetByteCount(_value);
            EnsureCapacity(length + sizeof(int) + byteCount);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(length, sizeof(int)), byteCount);
            if (byteCount > 0)
            {
                StrictUtf8.GetBytes(_value, 0, _value.Length, buffer, length + sizeof(int));
            }
            length += sizeof(int) + byteCount;
        }

        public byte ReadByte(bool _moveReadPos = true)
        {
            if (readPos < length)
            {
                byte _value = buffer[readPos];
                if (_moveReadPos) { readPos += 1; }
                return _value;
            }
            throw new Exception("Could not read value of type 'byte'!");
        }

        public byte[] ReadBytes(int _length, bool _moveReadPos = true)
        {
            if (_length >= 0 && readPos <= length - _length)
            {
                byte[] _value = new byte[_length];
                if (_length > 0) Buffer.BlockCopy(buffer, readPos, _value, 0, _length);
                if (_moveReadPos) { readPos += _length; }
                return _value;
            }
            throw new Exception("Could not read value of type 'byte[]'!");
        }

        public int ReadInt(bool _moveReadPos = true)
        {
            if (readPos <= length - sizeof(int))
            {
                int _value = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(readPos, sizeof(int)));
                if (_moveReadPos) { readPos += sizeof(int); }
                return _value;
            }
            throw new Exception("Could not read value of type 'int'!");
        }

        public float ReadFloat(bool _moveReadPos = true)
        {
            if (readPos <= length - sizeof(float))
            {
                float _value = BitConverter.Int32BitsToSingle(
                    BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(readPos, sizeof(float))));
                if (_moveReadPos) { readPos += sizeof(float); }
                return _value;
            }
            throw new Exception("Could not read value of type 'float'!");
        }

        public bool ReadBool(bool _moveReadPos = true)
        {
            if (readPos < length)
            {
                bool _value = buffer[readPos] != 0;
                if (_moveReadPos) { readPos += 1; }
                return _value;
            }
            throw new Exception("Could not read value of type 'bool'!");
        }

        public string ReadString(bool _moveReadPos = true)
        {
            if (buffer == null || readPos < 0 || readPos > length - sizeof(int))
                throw new InvalidDataException("Incomplete string length prefix.");

            int byteLength = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(readPos, sizeof(int)));
            int payloadStart = readPos + sizeof(int);
            if (byteLength < 0 || byteLength > length - payloadStart)
                throw new InvalidDataException("Invalid string byte length.");

            try
            {
                string value = StrictUtf8.GetString(buffer, payloadStart, byteLength);
                if (_moveReadPos) readPos = payloadStart + byteLength;
                return value;
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("Invalid UTF-8 string payload.", ex);
            }
        }

        public void EncryptPayload()
        {
            try
            {
                if (length < sizeof(int))
                {
                    throw new InvalidOperationException($"Packet missing length header: {length} bytes");
                }

                int plainLen = length - sizeof(int);
                int pad = AesBlockSize - (plainLen & (AesBlockSize - 1));
                int encryptedLen = plainLen + pad;
                int newPayloadLen = Constants.AES_IV_SIZE + encryptedLen + Constants.HMAC_SIZE;
                int totalLen = sizeof(int) + newPayloadLen;

                byte[] work = ArrayPool<byte>.Shared.Rent(encryptedLen);
                try
                {
                    if (plainLen > 0) Buffer.BlockCopy(buffer, sizeof(int), work, 0, plainLen);
                    work.AsSpan(plainLen, pad).Fill((byte)pad);

                    EnsureCapacity(totalLen);
                    BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, sizeof(int)), newPayloadLen);

                    ThreadCrypto crypto = ThreadCrypto.Instance;
                    crypto.Rng.GetBytes(crypto.Iv);
                    Buffer.BlockCopy(crypto.Iv, 0, buffer, sizeof(int), Constants.AES_IV_SIZE);

                    // CBC over cached ECB transform avoids per-packet native key-handle churn.
                    int cipherStart = sizeof(int) + Constants.AES_IV_SIZE;
                    XorBlock(work, 0, buffer, sizeof(int));
                    crypto.EcbEncryptor.TransformBlock(work, 0, AesBlockSize, buffer, cipherStart);
                    for (int offset = AesBlockSize; offset < encryptedLen; offset += AesBlockSize)
                    {
                        XorBlock(work, offset, buffer, cipherStart + offset - AesBlockSize);
                        crypto.EcbEncryptor.TransformBlock(work, offset, AesBlockSize, buffer, cipherStart + offset);
                    }

                    int hmacStart = cipherStart + encryptedLen;
                    if (!crypto.Hmac.TryComputeHash(
                            buffer.AsSpan(sizeof(int), Constants.AES_IV_SIZE + encryptedLen),
                            buffer.AsSpan(hmacStart, Constants.HMAC_SIZE),
                            out int written) || written != Constants.HMAC_SIZE)
                    {
                        throw new CryptographicException("HMAC computation failed.");
                    }

                    length = totalLen;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(work, clearArray: false);
                }
            }
            catch (Exception ex)
            {
                throw new Exception($"Error encrypting packet: {ex.Message}", ex);
            }
        }

        public void DecryptPayload()
        {
            try
            {
                if (length < sizeof(int) + Constants.AES_IV_SIZE + Constants.HMAC_SIZE)
                {
                    throw new Exception($"Packet too small for decryption: {length} bytes");
                }

                int packetLength = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(0, sizeof(int)));
                int encryptedDataStart = sizeof(int) + Constants.AES_IV_SIZE;
                int encryptedDataLength = packetLength - Constants.AES_IV_SIZE - Constants.HMAC_SIZE;

                if (encryptedDataLength <= 0)
                {
                    throw new Exception($"Invalid encrypted data length: {encryptedDataLength}");
                }

                int hmacStart = encryptedDataStart + encryptedDataLength;
                if (hmacStart > length - Constants.HMAC_SIZE || (encryptedDataLength & (AesBlockSize - 1)) != 0)
                {
                    throw new Exception($"Invalid encrypted packet bounds: {packetLength}");
                }

                ThreadCrypto crypto = ThreadCrypto.Instance;
                Span<byte> calculatedHmac = stackalloc byte[Constants.HMAC_SIZE];
                if (!crypto.Hmac.TryComputeHash(
                        buffer.AsSpan(sizeof(int), Constants.AES_IV_SIZE + encryptedDataLength),
                        calculatedHmac,
                        out int written) || written != Constants.HMAC_SIZE)
                {
                    throw new CryptographicException("HMAC computation failed.");
                }

                if (!FixedTimeEquals(calculatedHmac, buffer.AsSpan(hmacStart, Constants.HMAC_SIZE)))
                {
                    throw new Exception("HMAC verification failed - packet may have been tampered with!");
                }

                byte[] plain = ArrayPool<byte>.Shared.Rent(encryptedDataLength);
                try
                {
                    if (crypto.EcbDecryptor.CanTransformMultipleBlocks)
                    {
                        crypto.EcbDecryptor.TransformBlock(buffer, encryptedDataStart, encryptedDataLength, plain, 0);
                    }
                    else
                    {
                        for (int offset = 0; offset < encryptedDataLength; offset += AesBlockSize)
                        {
                            crypto.EcbDecryptor.TransformBlock(
                                buffer, encryptedDataStart + offset, AesBlockSize, plain, offset);
                        }
                    }

                    XorBlock(plain, 0, buffer, sizeof(int));
                    for (int offset = AesBlockSize; offset < encryptedDataLength; offset += AesBlockSize)
                    {
                        XorBlock(plain, offset, buffer, encryptedDataStart + offset - AesBlockSize);
                    }

                    int pad = plain[encryptedDataLength - 1];
                    if (pad < 1 || pad > AesBlockSize || pad > encryptedDataLength)
                    {
                        throw new CryptographicException("Padding is invalid and cannot be removed.");
                    }

                    int padDiff = 0;
                    for (int i = encryptedDataLength - pad; i < encryptedDataLength; i++)
                    {
                        padDiff |= plain[i] ^ pad;
                    }
                    if (padDiff != 0)
                    {
                        throw new CryptographicException("Padding is invalid and cannot be removed.");
                    }

                    int plainLen = encryptedDataLength - pad;
                    if (plainLen > 0) Buffer.BlockCopy(plain, 0, buffer, sizeof(int), plainLen);
                    length = sizeof(int) + plainLen;
                    readPos = 0;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(plain, clearArray: false);
                }
            }
            catch (Exception ex)
            {
                throw new Exception($"Error decrypting packet: {ex.Message}", ex);
            }
        }

        private static void XorBlock(byte[] dst, int dstOffset, byte[] src, int srcOffset)
        {
            var d = dst.AsSpan(dstOffset, AesBlockSize);
            var s = src.AsSpan(srcOffset, AesBlockSize);
            ulong d0 = BinaryPrimitives.ReadUInt64LittleEndian(d);
            ulong d1 = BinaryPrimitives.ReadUInt64LittleEndian(d.Slice(8));
            ulong s0 = BinaryPrimitives.ReadUInt64LittleEndian(s);
            ulong s1 = BinaryPrimitives.ReadUInt64LittleEndian(s.Slice(8));
            BinaryPrimitives.WriteUInt64LittleEndian(d, d0 ^ s0);
            BinaryPrimitives.WriteUInt64LittleEndian(d.Slice(8), d1 ^ s1);
        }

        private static bool FixedTimeEquals(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            if (a.Length != b.Length)
                return false;

            int result = 0;
            for (int i = 0; i < a.Length; i++)
            {
                result |= a[i] ^ b[i];
            }

            return result == 0;
        }

        private bool disposed = false;
        protected virtual void Dispose(bool _disposing)
        {
            if (!disposed)
            {
                if (_disposing)
                {
                    byte[]? toReturn = buffer;
                    buffer = null!;
                    length = 0;
                    readPos = 0;
                    if (toReturn != null)
                    {
                        ArrayPool<byte>.Shared.Return(toReturn, clearArray: false);
                    }
                }
                disposed = true;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
    }
}
