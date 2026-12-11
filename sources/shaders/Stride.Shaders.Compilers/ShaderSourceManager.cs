// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

using Stride.Core;
using Stride.Core.IO;
using Stride.Core.Serialization.Contents;
using Stride.Core.Storage;

namespace Stride.Shaders.Compilers
{
    /// <summary>
    /// Class ShaderSourceManager
    /// </summary>
    public class ShaderSourceManager
    {
        private readonly object locker = new object();
        private readonly Dictionary<string, ShaderSourceWithHash> loadedShaderSources = new Dictionary<string, ShaderSourceWithHash>();
        private readonly Dictionary<string, string> classNameToPath = new Dictionary<string, string>();
        private readonly HashSet<string> addedShaderSources = new HashSet<string>();

        /// <summary>
        /// The file provider used to load shader sources.
        /// </summary>
        private readonly IVirtualFileProvider fileProvider;

        private const string DefaultEffectFileExtension = ".sdsl";

        /// <summary>
        /// Gets the directory list.
        /// </summary>
        /// <value>The directory list.</value>
        public List<string> LookupDirectoryList { get; private set; }

        /// <summary>
        /// Gets or sets the URL mapping to file path.
        /// </summary>
        /// <value>The URL automatic file path.</value>
        public Dictionary<string, string> UrlToFilePath { get; set; }

        /// <summary>
        /// Gets or sets a value indicating whether [use file system]. (Currently used only by tests, made static)
        /// </summary>
        /// <value><c>true</c> if [use file system]; otherwise, <c>false</c>.</value>
        public bool UseFileSystem { get; set; }

        /// <summary>
        /// If enabled and on Windows, the shader source will try to be loaded from the original path first.
        /// Please note that in certain scenarios (like regression test) this feature can cause issues 
        /// in case the original file is in a different state than the one the app or game was built with.
        /// </summary>
        /// <remarks>For backward compatibility reason this is enabled by default.</remarks>
        public bool LoadFromOriginalPathFirst { get; set; } = true;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShaderSourceManager" /> class.
        /// </summary>
        /// <param name="fileProvider">The file provider to use for loading shader sources.</param>
        public ShaderSourceManager(IVirtualFileProvider fileProvider)
        {
            this.fileProvider = fileProvider;
            LookupDirectoryList = new List<string>();
            UrlToFilePath = new Dictionary<string, string>();
        }

        /// <summary>
        /// Adds the shader source registered manually.
        /// </summary>
        /// <param name="type">The type.</param>
        /// <param name="sourceCode">The source code.</param>
        /// <param name="sourcePath">The source path.</param>
        public void AddShaderSource(string type, string sourceCode, string sourcePath)
        {
            lock (locker)
            {
                var shaderSource = new ShaderSourceWithHash() { Source = sourceCode, Path = sourcePath };
                shaderSource.Hash = ObjectId.FromBytes(Encoding.UTF8.GetBytes(shaderSource.Source));
                loadedShaderSources[type] = shaderSource;
                classNameToPath[type] = sourcePath;
                addedShaderSources.Add(type);
            }
        }

        /// <summary>
        /// Gets the code of a shader class registered with <see cref="AddShaderSource"/>, which no file holds.
        /// </summary>
        /// <param name="type">The name of the class.</param>
        /// <param name="sourceCode">The code it was registered with.</param>
        /// <returns><c>true</c> when the class was registered with <see cref="AddShaderSource"/>.</returns>
        public bool TryGetAddedShaderSource(string type, [NotNullWhen(true)] out string? sourceCode)
        {
            lock (locker)
            {
                if (addedShaderSources.Contains(type) && loadedShaderSources.TryGetValue(type, out var shaderSource))
                {
                    sourceCode = shaderSource.Source;
                    return true;
                }
            }
            sourceCode = null;
            return false;
        }


        /// <summary>
        /// Deletes the shader cache for the specified shaders.
        /// </summary>
        /// <param name="modifiedShaders">The modified shaders.</param>
        public void DeleteObsoleteCache(HashSet<string> modifiedShaders)
        {
            lock (locker)
            {
                foreach (var shaderName in modifiedShaders)
                {
                    loadedShaderSources.Remove(shaderName);
                    classNameToPath.Remove(shaderName);
                    addedShaderSources.Remove(shaderName);
                }
            }
        }

        public ObjectId GetShaderSourceHash(string type)
        {
            return LoadShaderSource(type).Hash;
        }

        public static ShaderSourceWithHash CreateShaderSourceWithHash(string type, string source)
        {
            return new ShaderSourceWithHash
            {
                Path = type,
                Source = source,
                Hash = CalculateHashFromSource(source)
            };
        }

        /// <summary>
        /// Loads the shader source with the specified type name.
        /// </summary>
        /// <param name="type">The typeName.</param>
        /// <param name="shaderSourceCode">Optional shader source code. Can be use for shaders that don't have a source file</param>
        /// <returns>ShaderSourceWithHash.</returns>
        /// <exception cref="System.IO.FileNotFoundException">If the file was not found</exception>
        public ShaderSourceWithHash LoadShaderSource(string type, string? shaderSourceCode = null)
        {
            lock (locker)
            {
                ShaderSourceWithHash shaderSource;
                if (!loadedShaderSources.TryGetValue(type, out shaderSource))
                {
                    // Load from string
                    if (!string.IsNullOrWhiteSpace(shaderSourceCode))
                        return CreateShaderSourceWithHash(type, shaderSourceCode);

                    // Load file
                    var sourceUrl = FindFilePath(type);
                    if (sourceUrl != null)
                    {
                        shaderSource = new ShaderSourceWithHash();
                        if (!UrlToFilePath.TryGetValue(sourceUrl, out shaderSource.Path!))
                        {
                            shaderSource.Path = sourceUrl;
                        }

                        // On Windows and if enabled, try to load first from the original URL in order to get the latest version
                        if (Platform.IsWindowsDesktop && LoadFromOriginalPathFirst)
                        {
                            // TODO: the "/path" is hardcoded, used in ImportStreamCommand and EffectSystem. Find a place to share this correctly.
                            var pathUrl = sourceUrl + "/path";
                            if (FileExists(pathUrl))
                            {
                                using (var fileStream = OpenStream(pathUrl))
                                {
                                    string shaderSourcePath;
                                    using (var sr = new StreamReader(fileStream, Encoding.UTF8))
                                        shaderSourcePath = sr.ReadToEnd();

                                    if (File.Exists(shaderSourcePath))
                                    {
                                        byte[]? fileData = null;
                                        for (int tries = 10; tries >= 0; --tries)
                                        {
                                            try
                                            {
                                                fileData = File.ReadAllBytes(shaderSourcePath);
                                                break;
                                            }
                                            catch (IOException)
                                            {
                                                // Try again
                                            }
                                        }

                                        if (fileData != null)
                                        {
                                            // Replace path with a local path
                                            shaderSource.Path = Path.Combine(PlatformFolders.ApplicationBinaryDirectory, shaderSourcePath);
                                            shaderSource.Hash = ObjectId.FromBytes(fileData);

                                            // Note: we can't use Encoding.UTF8.GetString directly because there might be the UTF8 BOM at the beginning of the file
                                            using (StreamReader reader = new StreamReader(new MemoryStream(fileData), Encoding.UTF8))
                                                shaderSource.Source = reader.ReadToEnd();
                                        }
                                    }
                                }
                            }
                        }

                        if (shaderSource.Source == null)
                        {
                            using (var sourceStream = OpenStream(sourceUrl))
                            {
                                var databaseStream = sourceStream as IDatabaseStream;

                                using (var sr = new StreamReader(sourceStream))
                                {
                                    shaderSource.Source = sr.ReadToEnd();

                                    if (databaseStream == null)
                                    {
                                        sourceStream.Position = 0;
                                        var data = new byte[sourceStream.Length];
                                        sourceStream.ReadExactly(data, 0, (int)sourceStream.Length);
                                        shaderSource.Hash = ObjectId.FromBytes(data);
                                    }
                                    else
                                    {
                                        shaderSource.Hash = databaseStream.ObjectId;
                                    }
                                }
                            }
                        }

                        loadedShaderSources[type] = shaderSource;
                    }
                    else
                    {
                        throw new FileNotFoundException($"Unable to find shader [{type}]", $"{type}.sdsl");
                    }
                }
                return shaderSource;
            }
        }

        private static ObjectId CalculateHashFromSource(string source)
        {
            return ObjectId.FromBytes(Encoding.UTF8.GetBytes(source));
        }

        /// <summary>
        /// Determines whether a class with the specified type name exists.
        /// </summary>
        /// <param name="typeName">The typeName.</param>
        /// <returns><c>true</c> if a class with the specified type name exists; otherwise, <c>false</c>.</returns>
        public bool IsClassExists(string typeName)
        {
            return FindFilePath(typeName) != null;
        }

        public string? FindFilePath(string type)
        {
            lock (locker)
            {
                if (LookupDirectoryList == null)
                    return null;

                string? path = null;
                if (classNameToPath.TryGetValue(type, out path))
                    return path;

                foreach (var directory in LookupDirectoryList)
                {
                    var fileName = Path.ChangeExtension(type, DefaultEffectFileExtension);
                    var testPath = Path.Combine(directory, fileName).Replace('\\', '/'); // use / for directory separation to allow to work with both Storage and FileSystem.
                    if (FileExists(testPath))
                    {
                        path = testPath;
                        break;
                    }
                }

                if (path != null)
                {
                    classNameToPath.Add(type, path);
                }

                return path;
            }
        }

        private bool FileExists(string path)
        {
            if (UseFileSystem && Platform.Type == PlatformType.Windows)
            {
                var fileInfo = new FileInfo(path);
                return fileInfo.Exists;
            }
            return fileProvider.FileExists(path);
        }

        private Stream OpenStream(string path)
        {
            if (UseFileSystem && Platform.Type == PlatformType.Windows)
            {
                // Try several times in case of IOException
                for (int tries = 10; tries >= 0; --tries)
                {
                    try
                    {
                        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }
                    catch (IOException)
                    {
                        if (tries == 0)
                            throw;
                    }
                }
            }

            return fileProvider.OpenStream(path, VirtualFileMode.Open, VirtualFileAccess.Read, VirtualFileShare.Read);
        }

        public struct ShaderSourceWithHash
        {
            public string Path;
            public string Source;
            public ObjectId Hash;
        }
    }
}
