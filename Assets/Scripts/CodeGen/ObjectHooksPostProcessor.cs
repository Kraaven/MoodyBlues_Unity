using System.Linq;
using Unity.CompilationPipeline.Common.Diagnostics;
using Unity.CompilationPipeline.Common.ILPostProcessing;

namespace MoodyBlues.CodeGen
{
    /// <summary>
    /// Unity's entry point for the object hooks: rewrites calls to Instantiate, Destroy, SetActive,
    /// SetParent and their overloads into calls to MoodyBluesObjects. The work is in
    /// <see cref="ObjectHooksRewriter"/>; this only adapts it to Unity's post-processing interface.
    /// </summary>
    public sealed class ObjectHooksPostProcessor : ILPostProcessor
    {
        public override ILPostProcessor GetInstance() => this;

        public override bool WillProcess(ICompiledAssembly assembly)
        {
            if (assembly.InMemoryAssembly?.PeData == null) return false;
            return ObjectHooksRewriter.ShouldProcess(assembly.Name, assembly.Defines, assembly.References);
        }

        public override ILPostProcessResult Process(ICompiledAssembly compiledAssembly)
        {
            ObjectHooksResult result = ObjectHooksRewriter.Run(compiledAssembly.Name, compiledAssembly.InMemoryAssembly.PeData,
                compiledAssembly.InMemoryAssembly.PdbData, compiledAssembly.References);
            var diagnostics = result.Warnings.Select(w => new DiagnosticMessage
            {
                DiagnosticType = DiagnosticType.Warning,
                MessageData = w.Message,
                File = w.File,
                Line = w.Line,
            }).ToList();

            // A null assembly tells Unity nothing changed.
            InMemoryAssembly output = result.Pe == null ? null : new InMemoryAssembly(result.Pe, result.Pdb);
            return new ILPostProcessResult(output, diagnostics);
        }
    }
}
