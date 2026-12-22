// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// Writes a file so that a crash leaves the old or the new content behind.
    /// </summary>
    internal static class ReplacedFile
    {
        /// <summary>
        /// Writes a temporary file that then replaces <paramref name="path"/>.
        /// </summary>
        /// <remarks>
        /// A symbolic link is followed so its target is updated, the file mode
        /// is kept on Unix, and a file that cannot be replaced (e.g. a
        /// single-file bind mount) is written in place instead.
        /// </remarks>
        public static void WriteAllText(string path, string content)
        {
            string fileName = ResolveLinkTarget(path);
#if !NET8_0_OR_GREATER
            if (File.Exists(fileName) && (File.GetAttributes(fileName) & FileAttributes.ReparsePoint) != 0)
            {
                // The target of the link is unknown here; replacing the file
                // would replace the link.
                File.WriteAllText(fileName, content);
                return;
            }
#endif
            string? directory = Path.GetDirectoryName(Path.GetFullPath(fileName));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            string tempFileName = fileName + ".tmp";
            File.WriteAllText(tempFileName, content);
            try
            {
                if (File.Exists(fileName))
                {
#if NET8_0_OR_GREATER
                    if (!OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(tempFileName, File.GetUnixFileMode(fileName));
                    }
#endif
                    File.Replace(tempFileName, fileName, null);
                }
                else
                {
                    File.Move(tempFileName, fileName);
                }
            }
            catch (IOException)
            {
                // The file cannot be replaced by another file (a bind mount,
                // or a handle open without delete sharing): update it in
                // place as a last resort.
                File.WriteAllText(fileName, content);
                File.Delete(tempFileName);
            }
        }

        /// <summary>
        /// Returns the final target of <paramref name="fileName"/> when it is
        /// a symbolic link, so a save replaces the target and not the link.
        /// </summary>
        private static string ResolveLinkTarget(string fileName)
        {
#if NET8_0_OR_GREATER
            try
            {
                FileSystemInfo? target = new FileInfo(fileName).ResolveLinkTarget(returnFinalTarget: true);
                if (target != null)
                {
                    return target.FullName;
                }
            }
            catch (IOException)
            {
                // The file does not exist yet.
            }
#endif
            return fileName;
        }
    }
}
