using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace MoodyBlues.CodeGen
{
    /// <summary>
    /// Resolves the references of the assembly being post-processed from memory. ICompiledAssembly
    /// only lists direct references, but a type's members can mention assemblies it does not
    /// reference directly, so a miss falls back to the directories of the direct references
    /// (indirect references sit next to them). Files are read once into memory and opened with
    /// FileShare.ReadWrite, so a compile running beside the post-processor never hits a lock.
    /// </summary>
    internal sealed class ObjectHooksAssemblyResolver : IAssemblyResolver
    {
        private readonly Dictionary<string, string> _pathByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _directories = new HashSet<string>();
        private readonly Dictionary<string, AssemblyDefinition> _cache = new Dictionary<string, AssemblyDefinition>(StringComparer.OrdinalIgnoreCase);
        private readonly string _selfName;
        private AssemblyDefinition _self;

        public ObjectHooksAssemblyResolver(string selfName, IEnumerable<string> references)
        {
            _selfName = selfName;
            foreach (string reference in references)
            {
                _pathByName[Path.GetFileNameWithoutExtension(reference)] = reference;
                string directory = Path.GetDirectoryName(reference);
                if (!string.IsNullOrEmpty(directory)) _directories.Add(directory);
            }
        }

        /// <summary>The assembly being rewritten; references back to it resolve to the in-memory definition.</summary>
        public void SetSelf(AssemblyDefinition self) => _self = self;

        public AssemblyDefinition Resolve(AssemblyNameReference name) => Resolve(name, new ReaderParameters(ReadingMode.Deferred));

        public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            if (name.Name == _selfName && _self != null) return _self;

            string path = FindFile(name.Name);
            return path == null ? null : ResolveFile(path, parameters);
        }

        /// <summary>Reads (once) the assembly at <paramref name="path"/>.</summary>
        public AssemblyDefinition ResolveFile(string path, ReaderParameters parameters = null)
        {
            if (_cache.TryGetValue(path, out AssemblyDefinition cached)) return cached;

            parameters = parameters ?? new ReaderParameters(ReadingMode.Deferred);
            parameters.AssemblyResolver = this;
            AssemblyDefinition definition = AssemblyDefinition.ReadAssembly(ReadAll(path), parameters);
            _cache[path] = definition;
            return definition;
        }

        private string FindFile(string name)
        {
            if (_pathByName.TryGetValue(name, out string path)) return path;

            foreach (string directory in _directories)
            {
                string candidate = Path.Combine(directory, name + ".dll");
                if (!File.Exists(candidate)) continue;
                _pathByName[name] = candidate;
                return candidate;
            }

            return null;
        }

        private static MemoryStream ReadAll(string path)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var buffer = new byte[file.Length];
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = file.Read(buffer, read, buffer.Length - read);
                    if (n <= 0) throw new IOException("Unexpected end of file reading " + path);
                    read += n;
                }

                return new MemoryStream(buffer);
            }
        }

        public void Dispose()
        {
        }
    }
}
