using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Installations;

internal static unsafe partial class InstallationNativeMethods
{
    internal const uint FileListDirectory = 0x0001;
    internal const uint FileReadData = 0x0001;
    internal const uint FileWriteData = 0x0002;
    internal const uint FileTraverse = 0x0020;
    internal const uint FileReadAttributes = 0x0080;
    internal const uint FileWriteAttributes = 0x0100;
    internal const uint Delete = 0x0001_0000;
    internal const uint ReadControl = 0x0002_0000;
    internal const uint WriteDac = 0x0004_0000;
    internal const uint Synchronize = 0x0010_0000;

    internal const int SeFileObject = 1;
    internal const uint OwnerSecurityInformation = 0x1;
    internal const uint DaclSecurityInformation = 0x4;

    internal const uint FileShareRead = 0x1;
    internal const uint FileShareWrite = 0x2;
    internal const uint FileShareDelete = 0x4;

    internal const uint FileOpen = 1;
    internal const uint FileCreate = 2;
    internal const uint FileOpenIf = 3;

    internal const uint FileDirectoryFile = 0x0000_0001;
    internal const uint FileSynchronousIoNonAlert = 0x0000_0020;
    internal const uint FileNonDirectoryFile = 0x0000_0040;
    internal const uint FileOpenReparsePoint = 0x0020_0000;

    internal const uint ObjCaseInsensitive = 0x40;

    internal const uint FileAttributeDirectory = 0x10;
    internal const uint FileAttributeHidden = 0x2;
    internal const uint FileAttributeNormal = 0x80;
    internal const uint FileAttributeReparsePoint = 0x400;

    internal const int FileRenameInformationClass = 10;
    internal const int FileDispositionInformationClass = 13;
    internal const int FileDispositionInformationExClass = 64;

    internal const uint FileDispositionDelete = 0x1;
    internal const uint FileDispositionPosixSemantics = 0x2;
    internal const uint FileDispositionIgnoreReadOnlyAttribute = 0x10;

    internal const int FileStandardInfoClass = 1;
    internal const int FileBasicInformationClass = 4;
    internal const int FileAttributeTagInfoClass = 9;
    internal const int FileIdInfoClass = 18;
    internal const int FileFullDirectoryInfoClass = 14;
    internal const int FileFullDirectoryRestartInfoClass = 15;
    internal const int ErrorNoMoreFiles = 18;
    internal const int FileCaseSensitiveInfoClass = 23;
    internal const uint FileCsFlagCaseSensitiveDir = 0x1;

    internal const uint OpenExisting = 3;
    internal const uint FileFlagBackupSemantics = 0x0200_0000;
    internal const uint FileFlagOpenReparsePoint = 0x0020_0000;

    internal const uint DriveFixed = 3;
    internal const uint VolumeNameNone = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    internal struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public char* Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory;
        public UnicodeString* ObjectName;
        public uint Attributes;
        public void* SecurityDescriptor;
        public void* SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct IoStatusBlock
    {
        public nint Status;
        public nint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileStandardInfo
    {
        public long AllocationSize;
        public long EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending;
        public byte Directory;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileDispositionInfoEx
    {
        public uint Flags;
    }

    [LibraryImport("ntdll.dll")]
    internal static partial int NtCreateFile(
        out SafeFileHandle fileHandle,
        uint desiredAccess,
        ObjectAttributes* objectAttributes,
        IoStatusBlock* ioStatusBlock,
        long* allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        void* eaBuffer,
        uint eaLength);

    [LibraryImport("ntdll.dll")]
    internal static partial int NtSetInformationFile(
        SafeFileHandle fileHandle,
        IoStatusBlock* ioStatusBlock,
        void* fileInformation,
        uint length,
        int fileInformationClass);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int fileInformationClass,
        void* fileInformation,
        uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool FlushFileBuffers(SafeFileHandle file);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetVolumeInformationByHandle(
        SafeFileHandle file,
        char* volumeNameBuffer,
        uint volumeNameSize,
        uint* volumeSerialNumber,
        uint* maximumComponentLength,
        uint* fileSystemFlags,
        char* fileSystemNameBuffer,
        uint fileSystemNameSize);

    [LibraryImport("advapi32.dll")]
    internal static partial uint GetSecurityInfo(
        SafeFileHandle handle,
        int objectType,
        uint securityInfo,
        nint* owner,
        nint* group,
        nint* dacl,
        nint* sacl,
        nint* securityDescriptor);

    [LibraryImport("advapi32.dll")]
    internal static partial uint GetSecurityDescriptorLength(nint securityDescriptor);

    // Sets the security of exactly this object (NtSetSecurityObject); unlike SetSecurityInfo it does
    // not propagate inheritable entries into a directory tree, so it never walks through a link.
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetKernelObjectSecurity(
        SafeFileHandle handle,
        uint securityInformation,
        byte* securityDescriptor);

    [LibraryImport("kernel32.dll")]
    internal static partial nint LocalFree(nint memory);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint GetDriveType(string rootPathName);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    internal static partial uint GetFinalPathNameByHandle(
        SafeFileHandle file,
        char* filePath,
        uint bufferSize,
        uint flags);
}
