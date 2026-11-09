using System.Runtime.CompilerServices;

// 外部友元
[assembly: InternalsVisibleTo("YooAsset.Extension.Editor")]
[assembly: InternalsVisibleTo("YooAsset.Custom.Editor")]
[assembly: InternalsVisibleTo("YooAsset.EditorExtension")] // TEngine 本地：EditorExtension 扩展程序集（CustomBuildPipelineViewer 等继承 internal Viewer 类）
[assembly: InternalsVisibleTo("Assembly-CSharp-Editor")]
