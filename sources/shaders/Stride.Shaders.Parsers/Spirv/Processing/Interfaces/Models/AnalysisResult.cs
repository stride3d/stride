namespace Stride.Shaders.Spirv.Processing.Interfaces.Models;

internal record struct AnalysisResult(
    Dictionary<int, string> Names,
    Dictionary<int, StreamVariableInfo> Streams,
    OrderedDictionary<int, VariableInfo> Variables,
    Dictionary<int, CBufferInfo> CBuffers,
    Dictionary<int, ResourceGroup> ResourceGroups,
    Dictionary<int, ResourceInfo> Resources);
