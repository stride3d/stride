// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Stride.Core.IO;

public partial class FileSystemProvider
{
    private const uint DeleteAccess = 0x00010000;
    private const uint ShareReadWriteDelete = 0x7;
    private const uint OpenExisting = 3;
    private const int FileRenameInfoEx = 22;
    private const uint RenameReplaceIfExists = 0x1;
    private const uint RenamePosixSemantics = 0x2;

    /// <summary>
    /// Renames a file over another one with POSIX semantics, as <c>rename()</c> does on Unix.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="File.Move(string, string, bool)"/>, it replaces a destination that is open, if its readers share
    /// <see cref="FileShare.Delete"/>: they keep reading the old file. Returns <c>false</c> when it fails for any reason,
    /// such as a volume or a Windows version without POSIX renames, so that the caller falls back to <see cref="File.Move(string, string, bool)"/>.
    /// </remarks>
    private static unsafe bool TryReplaceFileWindows(string sourcePath, string destinationPath)
    {
        using var source = CreateFile(sourcePath, DeleteAccess, ShareReadWriteDelete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (source.IsInvalid)
            return false;

        // FILE_RENAME_INFO, followed by the destination path
        var nameOffset = (int)Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FileNameLength)) + sizeof(uint);
        var size = nameOffset + (destinationPath.Length + 1) * sizeof(char);
        var buffer = (byte*)NativeMemory.AllocZeroed((nuint)size);
        try
        {
            var info = (FileRenameInfo*)buffer;
            info->Flags = RenameReplaceIfExists | RenamePosixSemantics;
            info->FileNameLength = (uint)(destinationPath.Length * sizeof(char));
            destinationPath.CopyTo(new Span<char>(buffer + nameOffset, destinationPath.Length));
            return SetFileInformationByHandle(source, FileRenameInfoEx, buffer, (uint)size);
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfo
    {
        public uint Flags;
        public IntPtr RootDirectory;
        public uint FileNameLength;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetFileInformationByHandle(SafeFileHandle file, int fileInformationClass, void* fileInformation, uint bufferSize);
}
