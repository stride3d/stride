namespace Stride.Shaders.Parsing;

/// <summary>
/// Error messages for SDSL
/// </summary>
public static class SDSLErrorMessages
{
    // Parse errors
    public const string SDSL0001 = "SDSL0001: Unexpected token";
    public const string SDSL0002 = "SDSL0002: vector size not supported";
    public const string SDSL0003 = "SDSL0003: matrix size not supported";
    public const string SDSL0004 = "SDSL0004: Unfinished vector declaration";
    public const string SDSL0005 = "SDSL0005: Too many values";
    public const string SDSL0006 = "SDSL0006: wrong vector size";
    public const string SDSL0007 = "SDSL0007: Expecting number or vector value";
    public const string SDSL0008 = "SDSL0008: Unfinished vector declaration";
    public const string SDSL0009 = "SDSL0009: Expected <EOF>";
    public const string SDSL0010 = "SDSL0010: Expected statement";
    public const string SDSL0011 = "SDSL0011: Expected statement or end of block";
    public const string SDSL0012 = "SDSL0012: Expected parameter or end of block";
    public const string SDSL0013 = "SDSL0013: Expected semi colon";
    public const string SDSL0014 = "SDSL0014: Expected assignment or semi colon";
    public const string SDSL0015 = "SDSL0015: Expected expression";
    public const string SDSL0016 = "SDSL0016: Expected at least one space";
    public const string SDSL0017 = "SDSL0017: Expected identifier";
    public const string SDSL0018 = "SDSL0018: Expected closing parenthesis";
    public const string SDSL0019 = "SDSL0019: Expected closing bracket";
    public const string SDSL0020 = "SDSL0020: Expected postfix expression";
    public const string SDSL0021 = "SDSL0021: Expected accessor expression";
    public const string SDSL0022 = "SDSL0022: Expected And expression";
    public const string SDSL0023 = "SDSL0023: Expected Or expression";
    public const string SDSL0024 = "SDSL0024: Expected BitWiseOr expression";
    public const string SDSL0025 = "SDSL0025: Expected BitWiseXor expression";
    public const string SDSL0026 = "SDSL0026: Expected BitWiseAnd expression";
    public const string SDSL0027 = "SDSL0027: Expected equality expression";
    public const string SDSL0028 = "SDSL0028: Expected relational expression";
    public const string SDSL0029 = "SDSL0029: Expected shift expression";
    public const string SDSL0030 = "SDSL0030: Expected additive expression";
    public const string SDSL0031 = "SDSL0031: Expected multiplicative expression";
    public const string SDSL0032 = "SDSL0032: Expected variable name";
    public const string SDSL0033 = "SDSL0033: Expected semi colon";
    public const string SDSL0034 = "SDSL0034: Expected closing chevron";
    public const string SDSL0035 = "SDSL0035: Expected open parenthesis";
    public const string SDSL0036 = "SDSL0036: Expected initializer expression";
    public const string SDSL0037 = "SDSL0037: Expected condition expression";
    public const string SDSL0038 = "SDSL0038: Expected increment expression";
    public const string SDSL0039 = "SDSL0039: Expected shader class or effect";
    public const string SDSL0040 = "SDSL0040: Expected body declaration";
    public const string SDSL0041 = "SDSL0041: Expected expression or semi colon";
    public const string SDSL0042 = "SDSL0042: Expected prefix expression";
    public const string SDSL0048 = "SDSL0048: '{0}' is a reserved word and can't be a name. Rename it";
    public const string SDSL0049 = "SDSL0049: Code after the end of shader {0}. Only shader, effect and params declarations can follow: remove it, or move it into the shader";
    public const string SDSL0313 = "SDSL0313: An .sdfx file declares an effect with 'effect', not 'shader': write '{0}'";
    public const string SDSL0050 = "SDSL0050: {0} {1} is declared inside {2} {3}, but it is not a member of a {2}. Move it out of the block";
    public const string SDSL0051 = "SDSL0051: The code ends inside {0}, before its closing brace. Add the missing '}}'";


    // Semantic errors

    public const string SDSL0100 = "SDSL0100: Variable is not declared";
    public const string SDSL0101 = "SDSL0101: {0} is already declared in this block. Rename one of the two variables, or assign to the first one instead of declaring it again.";
    public const string SDSL0102 = "SDSL0102: Variable is not a constant";
    public const string SDSL0103 = "SDSL0103: {0} can't be assigned to: it is a value, not a variable. Assign to a variable, a member, an array element or a swizzle.";
    public const string SDSL0104 = "SDSL0104: Cannot infer type";
    public const string SDSL0105 = "SDSL0105: Unrecognized node";
    public const string SDSL0106 = "SDSL0106: Unsupported type";
    public const string SDSL0107 = "SDSL0107: Binary expression between vector and matrix is not implemented";
    public const string SDSL0108 = "SDSL0108: Couldn't figure out type for binary operation between {0} and {1}";
    public const string SDSL0109 = "SDSL0109: Could not resolve method {0} in type {1}";
    public const string SDSL0110 = "SDSL0110: Use of undeclared identifier '{0}'";
    public const string SDSL0111 = "SDSL0111: Unimplemented: {0}";
    public const string SDSL0112 = "SDSL0112: Could not resolve member {0} in expression {1} of type {2}";
    public const string SDSL0113 = "SDSL0113: Could not resolve member {0} in structure of type {1}";
    public const string SDSL0114 = "SDSL0114: {0}.{1}({2}) at line {3} implements abstract method {4}.{1} but is not marked 'override'. Add the 'override' keyword.";
    public const string SDSL0115 = "SDSL0115: {0}.{1}({2}) at line {3} hides inherited method {4}.{1} but is not marked 'override'. Add the 'override' keyword, or rename the method.";
    public const string SDSL0118 = "SDSL0118: {0} declares generic parameter '{1}' of type {2} at line {3}. Texture and sampler generic parameters are not supported. Declare a texture or sampler member instead, or use a ComputeColorTexture...Sampler shader with a texture key.";
    public const string SDSL0119 = "SDSL0119: Generic parameter '{1}' of {0} has type {2}, which can't take the value \"{3}\". A generic value given as text can be a bool, a number or a vector, or a name for a LinkType, Semantic or MemberName parameter. For a parameter key or an expression, declare the parameter as MemberName: the value replaces its name in the code. For a key to link a member to, declare it as LinkType.";
    public const string SDSL0145 = "SDSL0145: Swizzle {0} writes the same element twice. Write each element once.";
    public const string SDSL0160 = "SDSL0160: {0} takes {1}, but the call gives {2}.";
    public const string SDSL0161 = "SDSL0161: Argument {0} of the call to {1} has type {2}, which can't be converted to {3}.";
    public const string SDSL0162 = "SDSL0162: No overload of {0} can take these arguments:{1}";
    public const string SDSL0163 = "SDSL0163: The call {0} is ambiguous: these overloads match equally well:{1}\nCast the arguments to the parameter types of the one to call.";
    public const string SDSL0170 = "SDSL0170: [StreamOutput] on {0} is not supported: Stride shaders have no geometry shader stream output. Remove the attribute; to keep generated vertices, write them to a RWStructuredBuffer from a compute shader instead.";
    public const string SDSL0171 = "SDSL0171: Attribute [{0}] on method {1} is not supported. Remove it.";
    public const string SDSL0172 = "SDSL0172: Stream {0} has an initial value ({1}), but a stream has none. Remove it, and assign the value in the stage that writes the stream first (streams.{0} = {1};).";
    public const string SDSL0173 = "SDSL0173: The initial value of member {0} ({1}) is not a constant. A member's initial value is its default value, set by the application, so it must be a constant. To compute it from other members, declare it static (static {2} {0} = {1};), or compute it where it is used.";
    public const string SDSL0174 = "SDSL0174: cbuffer {0} mixes stage and non-stage members ({1} is stage, {2} is not). Split it: declare the stage members in a second cbuffer {0} block (blocks with the same name are merged into one cbuffer).";
    public const string SDSL0175 = "SDSL0175: {0}.{1}({2}) returns {3}, but the method it overrides, {4}.{1}({2}), returns {5}. Use the same return type.";
    public const string SDSL0176 = "SDSL0176: {0}.{1}({2}) is marked 'override', but no inherited method has this name and these parameters. Inherited: {3}. Use the parameters of the method to override, or remove 'override'.";
    public const string SDSL0177 = "SDSL0177: Not all code paths of {0}.{1} return a value. Add a return at the end of the method (a switch needs a default that returns).";
    public const string SDSL0164 = "SDSL0164: Argument {0} of the call to {1} is written back (out or inout parameter), but {2} can't be written to. Pass a variable, a member, an array element, or a swizzle that names each element once.";
    public const string SDSL0165 = "SDSL0165: composition {0} is used as a value, but a composition is a shader. Call its method instead, for example {1}.";
    public const string SDSL0166 = "SDSL0166: {0} calls abstract method {1}, but no shader of the effect overrides it. Mix in a shader that implements {1}.";
    public const string SDSL0167 = "SDSL0167: {0} is a method, but it is used here as a value. Call it with its arguments: {0}(...).";
    public const string SDSL0156 = "SDSL0156: {0} needs {1} values, but the initializer list has {2}. As in HLSL, braces only group: the values fill {0} in order.";
    public const string SDSL0157 = "SDSL0157: a {0} can't be in an initializer list. Only numbers, vectors, matrices, and structs and arrays of them can.";
    public const string SDSL0151 = "SDSL0151: {0}[{1}]: the index is a {2}, but a {3} takes a {4}, one value per coordinate, as in {0}[{5}].";
    public const string SDSL0155 = "SDSL0155: {0} (a matrix with one row or one column) is not supported yet. Use {1}.";
    public const string SDSL0180 = "SDSL0180: {0} is not supported: SDSL buffers have no hidden counter. Keep the elements in a RWStructuredBuffer<{1}> and the count in a second buffer, a RWStructuredBuffer<uint> updated with InterlockedAdd.";
    public const string SDSL0181 = "SDSL0181: Buffer parameter '{0}' of {1} is '{2}': a buffer parameter always refers to the caller's buffer, so it can't be out or inout. Remove '{2}'.";
    public const string SDSL0195 = "SDSL0195: {0} holds an int, uint or bool matrix ({1}), which can't be in a cbuffer or a buffer yet. Use an array of {2} instead, or a float matrix; a static matrix (or a local one) works.";
    public const string SDSL0196 = "SDSL0196: {0}.{1}({2}) overrides a method that several shaders declare: {3}. Name the one it overrides: 'override {4} {5}.{1}({6})'.";
    public const string SDSL0197 = "SDSL0197: {0} is declared by several shaders that {1} inherits: {2}. {3}";
    public const string SDSL0198 = "SDSL0198: {0}.{1}: {0} is both a member of {2} and a shader that {2} inherits, which has a method {1} too. Rename the member.";
    public const string SDSL0199 = "SDSL0199: {0}.{1}({2}) is declared as {3}.{1}, but {4}";
    public const string SDSL0316 = "SDSL0316: {0} is a {1}, which a cbuffer can't hold: a cbuffer holds values. Declare it in 'rgroup {2}' instead, which gives it the same resource group.";
    public const string SDSL0317 = "SDSL0317: [Link({0})]: {0} is not a generic parameter of this shader. To use the key {0}, write it in quotes: [Link(\"{0}\")].";
    public const string SDSL0318 = "SDSL0318: [{0}]: the count of [unroll] is the most iterations of the loop, a constant integer greater than 0. Write a number such as [unroll(8)], a static const value, or [unroll] without a count.";
    public const string SDSL0319 = "SDSL0319: {0} is not a type in SDSL. Write SamplerState, or SamplerComparisonState for a comparison sampler.";
    public const string SDSL0320 = "SDSL0320: {0}: a typed buffer can't hold a bool, as its elements are read and written in a texel format, and none holds a bool. Write {1} instead, with 1 for true and 0 for false, and compare the value with 0 where you read it.";
    public const string SDSL0321 = "SDSL0321: The initial value of static {0} ({1}) {2}. It can read constants, members, and the statics declared before it, and call intrinsics and the methods of a shader that {3} doesn't inherit. Compute the value where it is used, or in a method.";
    /// <summary>SDSL0321, found in a method that the initial value calls when the effect is mixed.</summary>
    public const string SDSL0321Mixed = "SDSL0321: The initial value of static {0} {1}. The statics of an effect are set in the order of its shaders, those of a shader after those of the shaders it inherits. Compute the value where it is used, or in a method.";
    public const string SDSL0322 = "SDSL0322: The initial value of static {0} {1}. It can't write members, statics or buffers, read streams, or do what only a pixel shader does. Compute the value where it is used, or in a method.";
    public const string SDSL0323 = "SDSL0323: The value of constant {0} ({1}) is not a compile-time constant. To compute it when the shader runs, declare it static without const (static {2} {0} = {1};).";
    public const string SDSL0324 = "SDSL0324: {0} is not supported. {1}";
    public const string SDSL0325 = "SDSL0325: typedef {0}: {0} is already the name of a type. Give the typedef another name.";
    public const string SDSL0326 = "SDSL0326: {0} gets no parameter key, as its type {1} has no C# type: C# code can't set it yet. To set it from C#, give it a type that has one, such as float4x4 for a matrix, or float4 or int4 values.";
    public const string SDSL0327 = "SDSL0327: {0}: a composition or a member whose type has generic arguments ({1}) isn't supported. Declare it with a shader that has none, such as one that {2} inherits, and choose {1} in the effect (mixin compose {0} = {1};).";
    public const string SDSL0328 = "SDSL0328: {0} runs in the {1} shader and calls {2}, the entry point of the {3} shader. A stage can't call the entry point of another stage: move the code that both need to a method that both call.";
    public const string SDSL0150 = "SDSL0150: {0} has no member '{1}'. To get the size of a buffer, call {2}.GetDimensions({3}).";
    public const string SDSL0190 = "SDSL0190: Unknown type {0}. Check its name; a struct or a shader must be declared in this shader, one it inherits, or another shader file.";
    public const string SDSL0191 = "SDSL0191: {1} inherits from {0}, but shader {0} can't be found. Check its name, and that its .sdsl file is with the other shaders.";
    public const string SDSL0192 = "SDSL0192: {0}.{1}: {1} is {2}, so '{0}.' doesn't apply to it. Write {1}.";
    public const string SDSL0193 = "SDSL0193: Can't convert {0} to {1}: HLSL doesn't add components implicitly. Write them: {1}(value, ...).";
    public const string SDSL0194 = "SDSL0194: Stream {0} is read{1} before any stage writes it, and it has no semantic, so it can't come from a vertex buffer. Write streams.{0} before reading it, or give it a semantic if it is a vertex buffer input.";
    public const string SDSL0185 = "SDSL0185: {0} works on an int or uint, but its destination {1} has type {2}. Use an int or uint element of a buffer, a texture or a groupshared variable (for a float, store its bits with asuint and update it with InterlockedCompareExchange).";
    public const string SDSL0186 = "SDSL0186: The destination of {0}, {1}, is {2}: other threads don't see it. Use an element of a RWStructuredBuffer, RWBuffer or RWTexture, or a groupshared variable.";
    public const string SDSL0187 = "SDSL0187: {0} on a float is not supported: on Vulkan it needs float atomics, which Stride doesn't enable. Store the float's bits in an int or uint (asuint, asfloat) and update it with InterlockedCompareExchange.";
    public const string SDSL0188 = "SDSL0188: {0}: 64-bit atomic operations are not supported (Direct3D 11 has none). Use a 32-bit int or uint.";
    public const string SDSL0168 = "SDSL0168: The effect gives two different codes for shader class {0} (ShaderClassString). One effect has one class of a name: give the other class another name.";
    public const string SDSL0189 = "SDSL0189: This texture offset is not a constant, even with the methods inlined and the [unroll] loops unrolled. Use a literal, a static const value, or the counter of an [unroll] loop with constant bounds; a value from a cbuffer, a stream or a loop without [unroll] can't be an offset.";

    // HLSL warnings: valid HLSL that is probably a mistake, reported when a class compiles
    public const string SDSL0219 = "SDSL0219: comma expression ({0}): the values before the last are dropped, the result is {1}. To build a vector, write its type: float4(...).";
    public const string SDSL0220 = "SDSL0220: {0} on {1} is ignored: Stride lays out cbuffers and binds resources itself. Remove it.";

    // SDSL warnings
    public const string SDSL0236 = "SDSL0236: the value of composition {0} is ignored: a composition gets its shader from the effect, not from a value. Remove '= {1}'.";
    public const string SDSL0232 = "SDSL0232: {0} has lower precedence than {1}: {2} computes {3} first. Add parentheses to make it clear.";
    public const string SDSL0242 = "SDSL0242: & within |: {0} computes {1} first. Add parentheses around it to make it clear.";
    public const string SDSL0243 = "SDSL0243: && within ||: {0} computes {1} first. Add parentheses around it to make it clear.";
    public const string SDSL0244 = "SDSL0244: {0} has lower precedence than {1}: {2} computes {3} first. Add parentheses to make it clear.";
}
