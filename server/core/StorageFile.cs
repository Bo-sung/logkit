using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LogServer;

public static class StorageFile
{
    // 경로 수에 관계없이 고정된 잠금을 사용한다. 임시 파일 쓰기는 병렬로 진행한다.
    private static readonly object[] _replaceLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

    public static FileStream OpenRead(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public static string ReadText(string path)
    {
        using FileStream stream = OpenRead(path);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static byte[] ReadBytes(string path)
    {
        using FileStream stream = OpenRead(path);
        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public static void WriteAtomicText(string path, string content, Encoding encoding)
    {
        WriteAtomic(path, stream =>
        {
            using StreamWriter writer = new(stream, encoding, leaveOpen: true);
            writer.Write(content);
        });
    }

    public static void WriteAtomicBytes(string path, byte[] bytes) =>
        WriteAtomic(path, stream => stream.Write(bytes));

    private static void WriteAtomic(string path, Action<FileStream> write)
    {
        path = Path.GetFullPath(path);
        for (int attempt = 0; ; attempt++)
        {
            string temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            bool ownsTemp = false;
            try
            {
                using (FileStream stream = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemp = true;
                    write(stream);
                }

                Replace(temp, path);
                ownsTemp = false;
                return;
            }
            catch (Exception ex) when (attempt < 3 && IsWindowsLockError(ex))
            {
                Thread.Sleep(20 << attempt);
            }
            finally
            {
                if (ownsTemp)
                {
                    try { File.Delete(temp); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
    }

    private static void Replace(string temp, string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(temp, path, overwrite: true);
            return;
        }

        uint hash = unchecked((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(path));
        lock (_replaceLocks[hash % _replaceLocks.Length])
        {
            try
            {
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (IsWindowsLockError(ex))
            {
                // MoveFileEx는 삭제 공유를 허용한 읽기 핸들이 있어도 실패할 수 있다.
                if (!TryRenameWithOpenReaders(temp, path))
                {
                    throw;
                }
            }
        }
    }

    private static bool TryRenameWithOpenReaders(string temp, string path)
    {
        const uint deleteAccess = 0x00010000;
        const int fileRenameInfoEx = 22;
        const uint replaceIfExists = 0x1;
        const uint posixSemantics = 0x2;

        using SafeFileHandle source = CreateFileW(temp, deleteAccess, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        if (source.IsInvalid)
        {
            return false;
        }

        // FILE_RENAME_INFO의 Flags 뒤에 포인터 경계로 정렬된 RootDirectory(NULL)가 온다.
        int lengthOffset = 2 * IntPtr.Size;
        int nameOffset = lengthOffset + sizeof(uint);
        int nameBytes = Encoding.Unicode.GetByteCount(path);
        byte[] info = new byte[nameOffset + nameBytes + sizeof(char)];
        BinaryPrimitives.WriteUInt32LittleEndian(info, replaceIfExists | posixSemantics);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(lengthOffset), (uint)nameBytes);
        Encoding.Unicode.GetBytes(path, info.AsSpan(nameOffset));
        return SetFileInformationByHandle(source, fileRenameInfoEx, info, (uint)info.Length);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr securityAttributes, FileMode creationDisposition, uint flags, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        byte[] info, uint size);

    private static bool IsWindowsLockError(Exception ex) =>
        OperatingSystem.IsWindows() && (ex is UnauthorizedAccessException
            || (ex is IOException && (ex.HResult & 0xffff) is 32 or 33));
}
