// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Diagnostics;
using Stride.Core.Reflection;
using Stride.Core.Serialization.Contents;
using Stride.Core.Yaml;

namespace Stride.Core.Assets.Diagnostics;

/// <summary>
/// Provides a specialized <see cref="LogMessage"/> to give specific information about an asset.
/// </summary>
public class AssetLogMessage : LogMessage
{
    /// <summary>
    /// The <see cref="LogMessage.Module"/> of every asset message.
    /// </summary>
    public const string LogModule = "Asset";

    /// <summary>
    /// Initializes a new instance of the <see cref="AssetLogMessage" /> class.
    /// </summary>
    /// <param name="package">The package.</param>
    /// <param name="assetReference">The asset reference.</param>
    /// <param name="type">The type.</param>
    /// <param name="messageCode">The message code.</param>
    /// <exception cref="ArgumentNullException">asset</exception>
    public AssetLogMessage(Package? package, IReference? assetReference, LogMessageType type, AssetMessageCode messageCode)
        : base(LogModule, type, AssetMessageStrings.ResourceManager.GetString(messageCode.ToString()) ?? messageCode.ToString())
    {
        Package = package;
        AssetReference = assetReference;
        MessageCode = messageCode;
        Related = [];
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AssetLogMessage" /> class.
    /// </summary>
    /// <param name="package">The package.</param>
    /// <param name="assetReference">The asset reference.</param>
    /// <param name="type">The type.</param>
    /// <param name="messageCode">The message code.</param>
    /// <param name="arguments">The arguments.</param>
    /// <exception cref="ArgumentNullException">asset</exception>
    public AssetLogMessage(Package? package, IReference? assetReference, LogMessageType type, AssetMessageCode messageCode, params object?[] arguments)
        : base(LogModule, type, string.Format(AssetMessageStrings.ResourceManager.GetString(messageCode.ToString()) ?? messageCode.ToString(), arguments))
    {
        Package = package;
        AssetReference = assetReference;
        MessageCode = messageCode;
        Related = [];
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AssetLogMessage" /> class.
    /// </summary>
    /// <param name="package">The package.</param>
    /// <param name="assetReference">The asset reference.</param>
    /// <param name="type">The type.</param>
    /// <param name="text">The log message text.</param>
    /// <exception cref="ArgumentNullException">asset</exception>
    public AssetLogMessage(Package? package, IReference? assetReference, LogMessageType type, string text)
        : base(LogModule, type, text)
    {
        Package = package;
        AssetReference = assetReference;
        MessageCode = AssetMessageCode.CompilationMessage;
        Related = [];
    }

    public static AssetLogMessage From(Package? package, IReference? assetReference, ILogMessage logMessage, string assetPath, int line = 0, int character = 0)
    {
        // Transform to AssetLogMessage
        if (logMessage is not AssetLogMessage assetLogMessage)
        {
            assetLogMessage = new AssetLogMessage(package, assetReference, logMessage.Type, AssetMessageCode.CompilationMessage, assetReference?.Location, logMessage.Text)
            {
                Exception = (logMessage as LogMessage)?.Exception,
                ExceptionInfo = logMessage.ExceptionInfo,
            };
        }

        // Set file (and location if available)
        assetLogMessage.File = assetPath;
        assetLogMessage.Line = line;
        assetLogMessage.Character = character;

        // Generate location (if it's a Yaml exception)
        if (logMessage is LogMessage { Exception: YamlException yamlException })
        {
            assetLogMessage.Line = yamlException.Start.Line;
            assetLogMessage.Character = yamlException.Start.Column;
        }

        return assetLogMessage;
    }

    public string File { get; set; }

    public int Line { get; set; }

    public int Character { get; set; }

    /// <summary>
    /// Gets the text prefixed with the asset location, and the position in the asset when known.
    /// </summary>
    public override string Text
    {
        get
        {
            if (AssetReference?.Location == null)
                return base.Text;
            return Line > 0 || Character > 0
                ? $"{AssetReference.Location}({Line + 1},{Character + 1}): {base.Text}"
                : $"{AssetReference.Location}: {base.Text}";
        }
    }

    /// <summary>
    /// Gets the text without the location prefix of <see cref="Text"/>, for formatters that print their own origin.
    /// </summary>
    public string TextWithoutLocation => base.Text;

    /// <summary>
    /// Gets or sets the message code.
    /// </summary>
    /// <value>The message code.</value>
    public AssetMessageCode MessageCode { get; set; }

    /// <summary>
    /// Gets or sets the code printed with the message: the name of <see cref="MessageCode"/>, unless set to another code, such as
    /// the ID of the upgrade step that the message is about (<c>Stride-4.5.0-P2</c>).
    /// </summary>
    public string Code
    {
        get => code ?? MessageCode.ToString();
        set => code = value;
    }
    private string? code;

    /// <summary>
    /// Gets or sets the asset this message applies to (optional).
    /// </summary>
    /// <value>The asset.</value>
    public IReference? AssetReference { get; set; }

    /// <summary>
    /// Gets or sets the package.
    /// </summary>
    /// <value>The package.</value>
    public Package? Package { get; }

    /// <summary>
    /// Gets or sets the member of the asset this message applies to. May be null.
    /// </summary>
    /// <value>The member.</value>
    public IMemberDescriptor Member { get; set; }

    /// <summary>
    /// Gets or sets the related references.
    /// </summary>
    /// <value>The related.</value>
    public List<IReference> Related { get; }
}
