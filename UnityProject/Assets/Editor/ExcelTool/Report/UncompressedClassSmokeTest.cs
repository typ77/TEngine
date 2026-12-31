using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Luban;
using TEngine;
using UnityEditor;
using UnityEngine;

namespace TEngine.Editor.ExcelTool.Report
{
    /// <summary>
    /// 无缓存类冒烟测试。
    /// 验证生成的 <c>XxxConfigUncompressed</c> 能加载 <c>useSharedCache=false</c>
    /// 导出的 bytes 并全量反序列化；同时回归确认压缩版类 <c>XxxConfig</c> 仍能正常加载压缩版 bytes。
    /// </summary>
    /// <remarks>
    /// 运行前置：先在 Unity 里执行 <c>Tools/配置表工具/生成全部数据(数据压缩)</c>（即 BuildConfigBytes），
    /// 确保 <c>XxxItemUncompressed</c>/<c>XxxConfigUncompressed</c> 已生成到
    /// <c>Editor/ExcelTool/Report/Generated/</c>（Editor-only 程序集 TEngine.Editor.ExcelTool.Report，
    /// 不入运行时 GameProto 程序集）并编译。否则 <see cref="Type.GetType"/> 会返回 null。
    /// </remarks>
    public static class UncompressedClassSmokeTest
    {
        /// <summary>
        /// 无缓存版类（XxxConfigUncompressed/XxxItemUncompressed）所在的 Editor-only 程序集名。
        /// 这些类生成在 Editor/ExcelTool/Report/Generated/ 下，由 TEngine.Editor.ExcelTool.Report
        /// asmdef 收纳（不入运行时 GameProto）。压缩版类 XxxConfig 仍在 GameProto。
        /// </summary>
        private const string UncompressedAssembly = "TEngine.Editor.ExcelTool.Report";

        /// <summary>
        /// 未压缩 bytes 落盘目录（相对 Assets）。ConfigBinaryWriter.Serialize 在 useSharedCache=false
        /// 时写入此目录（ConfigBinaryWriter.cs:38-40），独立于运行时 AssetRaw/Configs/Bytes，
        /// 导出未压缩不会污染玩家热更包，因此冒烟测试无需备份/恢复运行时目录。
        /// </summary>
        private const string GeneratedBytesDir = "Editor/ExcelTool/Report/GeneratedBytes";

        /// <summary>
        /// 测试目标表名（本项目示例表 Goods）。
        /// 文件名 = {TestTable}Config.bytes。
        /// </summary>
        private const string TestTable = "Goods";

        /// <summary>
        /// 运行冒烟测试。菜单：Tools/配置表工具/测试/无缓存类冒烟测试
        /// <para>
        /// 流程：反射导出未压缩 bytes 到 Report/GeneratedBytes/ → 读未压缩 bytes → 反射加载
        /// {TestTable}ConfigUncompressed 全量反序列化 → 读运行时压缩 bytes → 反射加载
        /// {TestTable}Config 回归 → 行数核对。
        /// </para>
        /// </summary>
        [MenuItem("Tools/配置表工具/测试/无缓存类冒烟测试")]
        public static void RunSmokeTest()
        {
            const string tag = "[冒烟测试]";
            const string table = TestTable;

            try
            {
                // 导出未压缩 bytes 到 Report/GeneratedBytes/（独立目录，不污染运行时）
                EditorUtility.DisplayProgressBar("冒烟测试", "导出未压缩 bytes (重读全部 Excel，请稍候) ...", 0.3f);
                ExportViaReflection(useSharedCache: false, buildScript: false);

                // 读未压缩 bytes（独立目录）
                string uncBytesDir = Path.Combine(Application.dataPath, GeneratedBytesDir);
                string uncBytesPath = Path.Combine(uncBytesDir, table + "Config.bytes");
                if (!File.Exists(uncBytesPath))
                {
                    Debug.LogError($"{tag} 未压缩 bytes 不存在: {uncBytesPath}");
                    return;
                }
                byte[] uncBytes = File.ReadAllBytes(uncBytesPath);

                // 读压缩 bytes（运行时目录）
                string compBytesDir = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigOutPutPath);
                string compBytesPath = Path.Combine(compBytesDir, table + "Config.bytes");
                if (!File.Exists(compBytesPath))
                {
                    Debug.LogError($"{tag} 压缩 bytes 不存在: {compBytesPath}，请先执行[生成全部数据(数据压缩)]");
                    return;
                }
                byte[] compBytes = File.ReadAllBytes(compBytesPath);

                long uncSize = uncBytes.Length;
                long compSize = compBytes.Length;
                Debug.Log($"{tag} bytes 大小：未压缩 {uncSize} B / 压缩 {compSize} B");

                // 反射加载 {table}ConfigUncompressed 并全量反序列化。
                // 无缓存类在 Editor-only 程序集 TEngine.Editor.ExcelTool.Report（不在 GameProto）。
                EditorUtility.DisplayProgressBar("冒烟测试", "加载未压缩类...", 0.6f);
                int uncCount = DeserializeAll(
                    $"TEngine.{table}ConfigUncompressed, {UncompressedAssembly}",
                    uncBytes,
                    "未压缩类",
                    tag);
                if (uncCount < 0) return; // 失败信息已在内部打印

                // 回归：压缩版类加载压缩版 bytes。压缩版类仍在运行时 GameProto 程序集。
                EditorUtility.DisplayProgressBar("冒烟测试", "回归压缩类...", 0.9f);
                int compCount = DeserializeAll(
                    $"TEngine.{table}Config, GameProto",
                    compBytes,
                    "压缩版类",
                    tag);
                if (compCount < 0) return;

                // 行数一致性核对
                if (uncCount != compCount)
                {
                    Debug.LogError($"{tag} 行数不一致！未压缩类={uncCount}，压缩版类={compCount}");
                    return;
                }

                Debug.Log(
                    $"{tag} <color=green>全部通过</color>：{table}ConfigUncompressed 与 {table}Config " +
                    $"均全量反序列化成功，行数={uncCount}/{compCount}，" +
                    $"未压缩={uncSize}B 压缩={compSize}B。");
            }
            catch (TargetInvocationException tie)
            {
                // 反射调用的内部异常会包在 TargetInvocationException 里，展开打印更易定位
                Debug.LogError($"{tag} 反射调用抛异常：{tie.InnerException ?? tie}");
            }
            catch (Exception e)
            {
                Debug.LogError($"{tag} 异常：{e}");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>
        /// 组合索引表验证。菜单：Tools/配置表工具/测试/无缓存类组合索引验证
        /// <para>
        /// 用含组合索引（##lb-labels## 的 ~ 前缀列）的表做未压缩加载：
        /// 验证 ScriptGenerator.BuildUncompressedConfigText 在
        /// <c>SharedCacheScope.Disable</c> 作用域内生成的 <c>XxxConfigUncompressed</c>
        /// 能正确加载 useSharedCache=false 的 bytes（ReadHead 跳过共享缓存前缀，直接 base.ReadHead +
        /// BuildCompoundIndex_*），全量反序列化不抛异常，且组合索引可查询。
        /// </para>
        /// </summary>
        [MenuItem("Tools/配置表工具/测试/无缓存类组合索引验证")]
        public static void RunCompoundIndexSmokeTest()
        {
            const string tag = "[组合索引验证]";
            // 源项目用 WorldCropLevel（组合键全 int 成员 + 共享缓存字段，覆盖价值最高）。
            // 本项目表仓当前无含组合索引的表——表不存在时给出跳过提示，待表仓加入 ~ 标记列的表后即可运行。
            const string table = "WorldCropLevel";

            try
            {
                // 导出未压缩 bytes 到 Report/GeneratedBytes/（独立目录，不污染运行时）
                EditorUtility.DisplayProgressBar("组合索引验证", "导出未压缩 bytes (重读全部 Excel，请稍候) ...", 0.3f);
                ExportViaReflection(useSharedCache: false, buildScript: false);

                // 读未压缩 bytes（独立目录）
                string uncBytesDir = Path.Combine(Application.dataPath, GeneratedBytesDir);
                string uncBytesPath = Path.Combine(uncBytesDir, table + "Config.bytes");
                if (!File.Exists(uncBytesPath))
                {
                    Debug.LogWarning(
                        $"{tag} 跳过：表仓无含组合索引的表 '{table}'（未生成 bytes）。" +
                        $"在任一表 ##lb-labels## 行加入 ~ 前缀列并重新导出后，本测试可验证组合索引链路。");
                    return;
                }
                byte[] uncBytes = File.ReadAllBytes(uncBytesPath);

                string aqName = $"TEngine.{table}ConfigUncompressed, {UncompressedAssembly}";

                // 同一实例上做：SetByteBuf（→ReadHead 含 base + BuildCompoundIndex_*）+ 全量反序列化 + 组合索引查询。
                // LoadConfigInstance 复用冒烟测试的全量反序列化路径，避免重复大段反射代码（DRY）。
                EditorUtility.DisplayProgressBar("组合索引验证", "加载未压缩类...", 0.6f);
                object tableInstance = LoadConfigInstance(aqName, uncBytes, "未压缩类", tag, out int count, out var configType);
                if (tableInstance == null) return; // 错误信息已打印
                Debug.Log($"{tag} {table}ConfigUncompressed.ReadHead 成功（含 BuildCompoundIndex_{table}）");

                // 验证组合索引方法存在 + 可查询（不抛）
                string getCompoundId = $"GetIdByCompoundKey_{table}";
                var getIdMethod = configType.GetMethod(getCompoundId);
                if (getIdMethod == null)
                {
                    Debug.LogError($"{tag} 找不到方法 {getCompoundId}（组合索引生成异常）");
                    return;
                }

                // 从 EnumerateCompoundIndex_* 取第一个键作为已知有效输入，再回查 GetIdByCompoundKey_*
                // 这样无需硬编码任何业务参数，跨数据变更自洽。
                string enumName = $"EnumerateCompoundIndex_{table}";
                var enumMethod = configType.GetMethod(enumName);
                if (enumMethod == null)
                {
                    Debug.LogError($"{tag} 找不到方法 {enumName}");
                    return;
                }

                int verified = 0;
                var enumerable = (IEnumerable)enumMethod.Invoke(tableInstance, null);
                foreach (var kvp in enumerable)
                {
                    // kvp 是 KeyValuePair<(int,int,int), int>：Key/Value 是属性（非字段），用 GetProperty。
                    var kvpType = kvp.GetType();
                    var tuple = kvpType.GetProperty("Key")?.GetValue(kvp);
                    var expectedIdObj = kvpType.GetProperty("Value")?.GetValue(kvp);
                    var itemFields = tuple.GetType().GetFields();
                    var args = new object[itemFields.Length];
                    for (int i = 0; i < itemFields.Length; i++) args[i] = itemFields[i].GetValue(tuple);
                    object gotId = getIdMethod.Invoke(tableInstance, args);

                    if (gotId == null || !gotId.Equals(expectedIdObj))
                    {
                        Debug.LogError($"{tag} 组合索引查询不一致：key={tuple} 期望 id={expectedIdObj} 实际 id={gotId}");
                        return;
                    }
                    verified++;
                }

                if (verified == 0)
                {
                    Debug.LogError($"{tag} 组合索引为空（EnumerateCompoundIndex_{table} 无条目），数据异常");
                    return;
                }

                Debug.Log(
                    $"{tag} <color=green>全部通过</color>：{table}ConfigUncompressed 加载+全量反序列化成功，" +
                    $"组合索引 {verified}/{count} 条可查询（GetIdByCompoundKey 回查一致）。");
            }
            catch (TargetInvocationException tie)
            {
                // 反射调用的内部异常会包在 TargetInvocationException 里，展开打印更易定位
                Debug.LogError($"{tag} 反射调用抛异常：{tie.InnerException ?? tie}");
            }
            catch (Exception e)
            {
                Debug.LogError($"{tag} 异常：{e}");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        // ---------------------------------------------------------------------
        // 复用基础设施：反射导出 + 反射加载配置类。
        // RunSmokeTest 与 RunCompoundIndexSmokeTest 共用，避免重复大段逻辑（DRY）。
        // ---------------------------------------------------------------------

        /// <summary>
        /// 反射调用 <c>ExcelDataTool.LoadAllExcelData</c>（private static）。
        /// 签名：<c>LoadAllExcelData(ExcelExportContext ctx, bool buildScript, bool buildBytes, bool buildLanguage)</c>。
        /// 构造一个自定义 useSharedCache 的 ctx，buildScript=false 避免重写已生成的代码文件。
        /// <para>
        /// useSharedCache=false 时 ConfigBinaryWriter.Serialize 把 bytes 写到
        /// <c>Editor/ExcelTool/Report/GeneratedBytes/</c>（独立目录，不污染运行时 AssetRaw/Configs/Bytes），
        /// 因此无需备份/恢复运行时目录。
        /// </para>
        /// </summary>
        /// <remarks>
        /// 本测试位于 TEngine.Editor.ExcelTool.Report asmdef，无法直接引用 Assembly-CSharp-Editor 里的
        /// ExcelDataTool/ExcelExportContext，因此全程用反射：按全名查找类型，Invoke 收 object 即可。
        /// </remarks>
        private static void ExportViaReflection(bool useSharedCache, bool buildScript)
        {
            // ExcelDataTool 在 Assembly-CSharp-Editor（TEngine.Editor.ExcelTool 命名空间），
            // 跨 asmdef 反射按全名查找。
            Type excelDataToolType = FindType("TEngine.Editor.ExcelTool.ExcelDataTool");
            if (excelDataToolType == null)
                throw new InvalidOperationException(
                    "找不到类型 TEngine.Editor.ExcelTool.ExcelDataTool（Assembly-CSharp-Editor 未加载？" +
                    "请确认 ExcelTool 程序集已编译）");

            // 复用 ExcelDataTool.CreateExportContext（private static）的路径逻辑，保证与正常导出路径一致
            var createCtxMethod = excelDataToolType.GetMethod(
                "CreateExportContext",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (createCtxMethod == null)
                throw new InvalidOperationException("ExcelDataTool.CreateExportContext 不可访问（反射失败）");

            // CreateExportContext(bool useSharedCache)：路径全部从 Settings.UpdateSetting 读取。
            // 返回 ExcelExportContext 实例，但该类型在 Assembly-CSharp-Editor，本 asmdef 无法静态引用，
            // 用 object 收住即可——后续 Invoke 本来就收 object。
            object ctx = createCtxMethod.Invoke(null, new object[] { useSharedCache });

            var loadMethod = excelDataToolType.GetMethod(
                "LoadAllExcelData",
                BindingFlags.NonPublic | BindingFlags.Static);
            if (loadMethod == null)
                throw new InvalidOperationException("ExcelDataTool.LoadAllExcelData 不可访问（反射失败）");

            // LoadAllExcelData(ctx, buildScript, buildBytes, buildLanguage)
            // buildBytes=true：写 bytes；buildScript=false：不重写代码；buildLanguage=false：不动多语言表
            loadMethod.Invoke(null, new object[] { ctx, buildScript, true, false });
        }

        /// <summary>
        /// 在所有已加载程序集中按全名查找类型（用于跨程序集反射 Assembly-CSharp-Editor 里的类型）。
        /// </summary>
        private static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(fullName);
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>
        /// 反射加载 Config 类，SetByteBuf + 全量 GetAllKeys + GetItem。
        /// 返回反序列化成功的行数；失败返回 -1（错误信息已打印）。
        /// </summary>
        private static int DeserializeAll(string assemblyQualifiedTypeName, byte[] bytes, string label, string tag)
        {
            object table = LoadConfigInstance(assemblyQualifiedTypeName, bytes, label, tag, out int count, out _);
            return table != null ? count : -1;
        }

        /// <summary>
        /// 反射加载 Config 类，SetByteBuf + 全量 GetAllKeys + GetItem，返回加载好的实例 + 反序列化行数。
        /// 失败返回 null（错误信息已打印）。供需要在同一实例上做额外断言（如组合索引查询）的用例复用。
        /// </summary>
        /// <param name="assemblyQualifiedTypeName">程序集限定类型名（如 <c>TEngine.GoodsConfigUncompressed, TEngine.Editor.ExcelTool.Report</c>）。</param>
        /// <param name="bytes">完整 bytes（含 head + data）。</param>
        /// <param name="label">日志里的类标签。</param>
        /// <param name="tag">日志前缀。</param>
        /// <param name="count">成功时为反序列化行数；失败时为 0。</param>
        /// <param name="resolvedType">成功时为解析到的 Type；失败时为 null。便于调用方继续反射其它成员。</param>
        private static object LoadConfigInstance(string assemblyQualifiedTypeName, byte[] bytes, string label, string tag,
            out int count, out Type resolvedType)
        {
            count = 0;
            resolvedType = null;

            var configType = Type.GetType(assemblyQualifiedTypeName);
            if (configType == null)
            {
                Debug.LogError($"{tag} 找不到类型 [{label}]：{assemblyQualifiedTypeName}。" +
                               "请确认已生成该类，且 Unity 已编译（执行过一次[生成全部数据(数据压缩)]触发重新生成+编译）。");
                return null;
            }
            resolvedType = configType;

            // 实例化（ConfigTableBase 派生，无参构造）
            object table;
            try
            {
                table = Activator.CreateInstance(configType);
            }
            catch (Exception e)
            {
                Debug.LogError($"{tag} [{label}] 实例化失败：{e}");
                return null;
            }

            // SetByteBuf(ByteBuf) — TableBase.cs，public（内部 ReadHead：base + 组合索引构建）
            var setByteBuf = configType.GetMethod("SetByteBuf", new[] { typeof(ByteBuf) });
            if (setByteBuf == null)
            {
                Debug.LogError($"{tag} [{label}] 找不到 SetByteBuf(ByteBuf) 方法");
                return null;
            }
            setByteBuf.Invoke(table, new object[] { new ByteBuf(bytes) });

            // 动态取 TKey：configType : TableBaseTemp<TKey, TItem>
            Type keyType = ResolveKeyType(configType);
            if (keyType == null)
            {
                Debug.LogError($"{tag} [{label}] 无法解析 TKey（找不到 TableBaseTemp<,> 基类）");
                return null;
            }

            // GetAllKeys() → List<TKey>
            var getAllKeys = configType.GetMethod("GetAllKeys", Type.EmptyTypes);
            if (getAllKeys == null)
            {
                Debug.LogError($"{tag} [{label}] 找不到 GetAllKeys() 方法");
                return null;
            }
            var keys = (IList)getAllKeys.Invoke(table, null);
            if (keys == null)
            {
                Debug.LogError($"{tag} [{label}] GetAllKeys() 返回 null");
                return null;
            }

            // GetItem(TKey, bool)
            var getItem = configType.GetMethod("GetItem", new[] { keyType, typeof(bool) });
            if (getItem == null)
            {
                Debug.LogError($"{tag} [{label}] 找不到 GetItem({keyType.Name}, bool) 方法");
                return null;
            }

            int n = 0;
            foreach (var key in keys)
            {
                var item = getItem.Invoke(table, new[] { key, /*silentIfAbsent:*/ (object)true });
                if (item == null)
                {
                    Debug.LogError($"{tag} [{label}] GetItem({key}) 返回 null（bytes 与类不匹配，可能 ReadHead 错位）");
                    return null;
                }
                n++;
            }

            count = n;
            Debug.Log($"{tag} [{label}] 全量反序列化成功：{n}/{keys.Count} 条");
            return table;
        }

        /// <summary>
        /// 沿基类链查找 <c>TableBaseTemp&lt;TKey,TItem&gt;</c>（位于全局命名空间），返回 TKey 的实际类型。
        /// 兼容中间存在其它派生层的情况。
        /// </summary>
        private static Type ResolveKeyType(Type configType)
        {
            for (Type t = configType; t != null && t != typeof(object); t = t.BaseType)
            {
                if (t.IsGenericType)
                {
                    var genericDef = t.GetGenericTypeDefinition();
                    // TableBaseTemp 在全局命名空间，Name="TableBaseTemp`2"，FullName 同名
                    if (genericDef.Name.StartsWith("TableBaseTemp", StringComparison.Ordinal))
                    {
                        var args = t.GetGenericArguments();
                        if (args.Length >= 1) return args[0];
                    }
                }
            }
            return null;
        }
    }
}
