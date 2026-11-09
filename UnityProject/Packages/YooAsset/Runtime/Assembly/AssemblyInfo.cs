using System.Runtime.CompilerServices;

// 内部友元
[assembly: InternalsVisibleTo("YooAsset.Editor")]
[assembly: InternalsVisibleTo("YooAsset.Tests")]
[assembly: InternalsVisibleTo("YooAsset.Tests.Editor")]

// 外部友元
[assembly: InternalsVisibleTo("YooAsset.MiniGame")]
[assembly: InternalsVisibleTo("YooAsset.Extension")]
[assembly: InternalsVisibleTo("YooAsset.Extension.Editor")]
[assembly: InternalsVisibleTo("YooAsset.Custom")]
[assembly: InternalsVisibleTo("YooAsset.Custom.Editor")]
// TEngine 本地：本地扩展程序集改名自上游样例（YooAsset.Extension → YooAsset.RuntimeExtension / YooAsset.EditorExtension），
// 使用了运行时 internal 类型（PackageBundle、IDownloadTextRequest 等），需补授权
[assembly: InternalsVisibleTo("YooAsset.RuntimeExtension")]
[assembly: InternalsVisibleTo("YooAsset.EditorExtension")]
[assembly: InternalsVisibleTo("Assembly-CSharp-Editor")]
