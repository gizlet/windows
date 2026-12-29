using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Gizlet.Windows;

static unsafe partial class Native
{
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint FileListDirectory = 0x00000001;
    public const uint FileReadData = 0x00000001;
    public const uint FileWriteData = 0x00000002;
    public const uint FileReadAttributes = 0x00000080;
    public const uint FileWriteAttributes = 0x00000100;
    public const uint DeleteAccess = 0x00010000;
    public const uint Synchronize = 0x00100000;
    public const uint FileShareRead = 1;
    public const uint FileShareWrite = 2;
    public const uint FileShareDelete = 4;
    public const uint OpenExisting = 3;
    public const uint FileFlagBackupSemantics = 0x02000000;
    public const uint FileFlagOpenReparsePoint = 0x00200000;
    public const uint FileFlagNoBuffering = 0x20000000;
    public const uint FileFlagWriteThrough = 0x80000000;

    public const uint ObjCaseInsensitive = 0x00000040;
    public const uint FileOpen = 0x00000001;
    public const uint FileOpenIf = 0x00000003;
    public const uint FileDirectoryFile = 0x00000001;
    public const uint FileSynchronousIoNonalert = 0x00000020;
    public const uint FileNonDirectoryFile = 0x00000040;
    public const uint FileOpenReparsePoint = 0x00200000;
    public const uint FileAttributeDirectory = 0x00000010;
    public const uint FileAttributeNormal = 0x00000080;
    public const uint FileAttributeReparsePoint = 0x00000400;
    public const int FileBasicInfoClass = 0;
    public const int FileDispositionInfoClass = 4;
    public const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    public const int StatusNoSuchFile = unchecked((int)0xC000000F);
    public const int StatusFileIsADirectory = unchecked((int)0xC00000BA);
    public const int StatusNotADirectory = unchecked((int)0xC0000103);
    public const int StatusDirectoryNotEmpty = unchecked((int)0xC0000101);
    public const int ErrorDirNotEmpty = 145;

    public const uint IoctlStorageQueryProperty = 0x002D1400;
    public const uint IoctlStorageGetDeviceNumber = 0x002D1080;
    public const uint IoctlStorageCheckVerify2 = 0x002D0800;
    public const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    public const uint IoctlDiskGetDriveLayoutEx = 0x00070050;
    public const uint IoctlDiskGetPartitionInfoEx = 0x00070048;
    public const uint IoctlDiskUpdateProperties = 0x00070140;
    public const uint IoctlDiskDeleteDriveLayout = 0x0007C100;
    public const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;
    public const uint IoctlVolumeOnline = 0x0056C008;
    public const uint IoctlVolumeOffline = 0x0056C00C;
    public const uint FsctlLockVolume = 0x00090018;
    public const uint FsctlUnlockVolume = 0x0009001C;
    public const uint FsctlDismountVolume = 0x00090020;
    public const uint FsctlAllowExtendedDasdIo = 0x00090083;
    public const uint FsctlSetReparsePoint = 0x000900A4;
    public const uint FsctlDeleteReparsePoint = 0x000900AC;
    public const uint IoReparseTagMountPoint = 0xA0000003;
    public const uint SymbolicLinkFlagAllowUnprivilegedCreate = 0x2;
    public const uint IoctlStorageMediaRemoval = 0x002D4804;
    public const uint IoctlStorageEjectMedia = 0x002D4808;

    public const uint ProcessQueryLimitedInformation = 0x1000;
    public const uint TokenDuplicate = 0x0002;
    public const uint TokenImpersonate = 0x0004;
    public const uint TokenQuery = 0x0008;
    public const int SecurityImpersonation = 2;
    public const int TokenTypeImpersonation = 2;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeServerProcessId(SafeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetNamedPipeClientProcessId(SafeHandle pipe, out uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    public static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DuplicateTokenEx(nint token, uint access, nint attributes, int impersonationLevel, int tokenType, out nint duplicate);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(nint handle);

    public const uint DuplicateSameAccess = 0x2;
    public const uint HandleFlagInherit = 0x1;

    [LibraryImport("kernel32.dll")]
    public static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DuplicateHandle(nint sourceProcess, SafeHandle source, nint targetProcess, out nint target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetHandleInformation(SafeHandle handle, out uint flags);

    public const uint DigcfPresent = 0x2;
    public const uint DigcfDeviceInterface = 0x10;
    public static readonly Guid DiskInterface = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeviceIoControl(SafeFileHandle device, uint code, void* input, uint inputSize, void* output, uint outputSize, out uint returned, nint overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FlushFileBuffers(SafeFileHandle file);

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstVolumeW", SetLastError = true)]
    public static partial nint FindFirstVolume(char* name, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextVolumeW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindNextVolume(nint find, char* name, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FindVolumeClose(nint find);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNamesForVolumeNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumePathNamesForVolumeName(string volume, char* names, uint length, out uint returned);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeInformation(string root, char* label, uint labelLength, out uint serial, out uint maxComponent, out uint flags, char* fileSystem, uint fileSystemLength);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeInformationByHandle(SafeFileHandle file, char* label, uint labelLength, out uint serial, out uint maxComponent, out uint flags, char* fileSystem, uint fileSystemLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, void* buffer, uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, void* buffer, uint bufferSize);

    [LibraryImport("ntdll.dll")]
    public static partial int NtCreateFile(
        out nint fileHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        nint allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        nint eaBuffer,
        uint eaLength);

    [StructLayout(LayoutKind.Sequential)]
    public struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumePathName(string path, char* volume, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetVolumeNameForVolumeMountPoint(string mountPoint, char* volume, uint length);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateSymbolicLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool CreateSymbolicLink(string symlinkFileName, string targetFileName, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CreateHardLink(string fileName, string existingFileName, nint securityAttributes);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", SetLastError = true)]
    public static partial nint SetupDiGetClassDevs(in Guid classGuid, nint enumerator, nint parent, uint flags);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetupDiEnumDeviceInterfaces(nint devices, nint deviceInfo, in Guid interfaceGuid, uint index, ref DeviceInterfaceData data);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfaceDetailW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetupDiGetDeviceInterfaceDetail(nint devices, ref DeviceInterfaceData data, void* detail, uint detailSize, out uint required, nint deviceInfo);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetupDiDestroyDeviceInfoList(nint devices);

    [LibraryImport("setupapi.dll", EntryPoint = "SetupDiGetDevicePropertyW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetupDiGetDeviceProperty(nint devices, ref DevInfoData device, in DevPropKey key, out uint type, void* buffer, uint size, out uint required, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct DevInfoData
    {
        public uint Size;
        public Guid ClassGuid;
        public uint DevInst;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DevPropKey(Guid fmtid, uint pid)
    {
        public Guid Fmtid = fmtid;
        public uint Pid = pid;
    }

    /// <summary>DEVPKEY_Device_LastArrivalDate: when the device last came, as a FILETIME.</summary>
    public static readonly DevPropKey LastArrivalDate = new(new Guid("83da6326-97a6-4088-9453-a1923f573b29"), 102);
    public const uint DevPropTypeFiletime = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceInterfaceData
    {
        public uint Size;
        public Guid InterfaceClass;
        public uint Flags;
        public nuint Reserved;
    }

    /// <summary>A handle for queries only: no read or write access, which needs no elevation.</summary>
    public static SafeFileHandle OpenForQuery(string path) =>
        CreateFile(path, 0, FileShareRead | FileShareWrite, 0, OpenExisting, 0, 0);

    /// <summary>Runs an IOCTL into a buffer, returning the bytes written, or -1 with the error in <paramref name="error"/>.</summary>
    public static int Ioctl(SafeFileHandle handle, uint code, ReadOnlySpan<byte> input, Span<byte> output, out int error)
    {
        fixed (byte* inPointer = input)
        fixed (byte* outPointer = output)
        {
            if (DeviceIoControl(handle, code, inPointer, (uint)input.Length, outPointer, (uint)output.Length, out var returned, 0))
            {
                error = 0;
                return (int)returned;
            }
            error = Marshal.GetLastPInvokeError();
            return -1;
        }
    }

    public static void IoctlOrThrow(SafeFileHandle handle, uint code)
    {
        if (Ioctl(handle, code, [], [], out var error) < 0) throw new Win32Exception(error);
    }
}
