using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Luban;
using TEngine;
using UnityEditor;
using UnityEngine;

namespace TEngine.Editor.ExcelTool.Report
{
    /// <summary>
    /// 配置表往返测试（字段级校验）。
    /// <para>
    /// 把 Excel 源数据用 <c>useSharedCache=true</c> 导出成运行时压缩 bytes（写到
    /// <c>AssetRaw/Configs/Bytes/{className}Config.bytes</c>），再反射加载压缩版类
    /// （<c>TEngine.{className}Config, GameProto</c>）把 bytes 反序列化成 item，
    /// 最后和 <c>ctx.DataDict</c> 里的 Excel 源数据按 ConfigData.Name
    /// 逐字段配对、按类型语义对比，验证写读对称。
    /// </para>
    /// <para>
    /// 不同于 <see cref="UncompressedClassSmokeTest"/>（只统计能否全量反序列化 N 行不抛异常），
    /// 本测试断言每个字段反序列化后的值 == 用 <c>ReadExcel.ParseValue</c> 把 Excel 源串解析出来的值，
    /// 能把字段错位/写读不对称的 bug 直接暴露出来。
    /// </para>
    /// </summary>
    /// <remarks>
    /// 跨程序集约束：本测试位于 TEngine.Editor.ExcelTool.Report asmdef，无法静态引用
    /// Assembly-CSharp-Editor 里的 ExcelDataTool / ExcelExportContext / ReadExcel / ConfigData，
    /// 因此全程反射：<see cref="FindType"/> 按全名查找、<see cref="InvokeParseValue"/> 反射调
    /// <c>ReadExcel.ParseValue</c>。压缩版 Config 类 + RewardObject/ConditionObject 等
    /// 自定义对象在 GameProto 程序集，Report asmdef 已引用，可直接静态引用。
    /// </remarks>
    public static class ConfigRoundTripTest
    {
        /// <summary>
        /// 压缩版 Config 类所在程序集。<see cref="Type.GetType"/> 用程序集限定名解析。
        /// </summary>
        private const string GameProtoAssembly = "GameProto";

        /// <summary>
        /// 运行压缩测试入口。菜单：Tools/配置表工具/测试/配置表往返测试(字段级校验)
        /// <para>
        /// 流程：反射导出(useSharedCache=true) 写运行时 bytes → ctx.DataDict 持源数据 →
        /// 逐表反射加载压缩版类 → 全量 GetItem → 按 Name 配对、按类型语义对比 → 汇总。
        /// </para>
        /// </summary>
        [MenuItem("Tools/配置表工具/测试/配置表往返测试(字段级校验)")]
        public static void RunRoundTripTest()
        {
            const string tag = "[往返测试]";

            var stats = new TestStats();
            try
            {
                // 1. 反射导出：useSharedCache=true 写运行时 AssetRaw/Configs/Bytes（同格式覆盖，不破坏），
                //    返回的 ctx 持有 ctx.DataDict（Dictionary<string, List<ConfigData[]>>）作为源数据。
                EditorUtility.DisplayProgressBar("往返测试", "导出压缩 bytes（重读全部 Excel，请稍候）...", 0.05f);
                object ctx = ExportCompressedViaReflection();
                if (ctx == null)
                {
                    Debug.LogError($"{tag} 导出失败：未拿到 ExcelExportContext 实例");
                    return;
                }

                // 2. 反射拿 ctx.DataDict（跨程序集，无法静态引用 ExcelExportContext）
                IDictionary dataDict = GetDataDict(ctx);
                if (dataDict == null || dataDict.Count == 0)
                {
                    Debug.LogError($"{tag} ctx.DataDict 为空（Excel 未加载？）");
                    return;
                }

                stats.TotalTables = dataDict.Count;

                // 运行时 bytes 目录（与 ConfigBinaryWriter useSharedCache=true 写入路径一致）
                string bytesDir = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigOutPutPath);

                // 3. 逐表逐行逐字段对比
                var tables = dataDict.Keys.Cast<string>().OrderBy(n => n).ToList();
                int tableIndex = 0;
                foreach (var className in tables)
                {
                    tableIndex++;
                    if (EditorUtility.DisplayCancelableProgressBar(
                            "往返测试",
                            $"对比表 {tableIndex}/{tables.Count}: {className}",
                            Mathf.Lerp(0.1f, 0.95f, (float)tableIndex / tables.Count)))
                    {
                        Debug.LogWarning($"{tag} 用户取消，已测 {tableIndex - 1}/{tables.Count} 张表");
                        break;
                    }

                    var rows = (IList)dataDict[className]; // List<ConfigData[]>
                    stats.TotalRows += rows.Count;
                    CompareTable(tag, className, rows, bytesDir, stats);
                }

                PrintSummary(tag, stats);
            }
            catch (TargetInvocationException tie)
            {
                // 反射调用的内部异常会包在 TargetInvocationException 里，展开打印更易定位
                Debug.LogError($"{tag} 反射调用抛异常：{Unwrap(tie)}");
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
        // 反射导出 + 反射拿 DataDict（跨程序集，仿 UncompressedClassSmokeTest）
        // ---------------------------------------------------------------------

        /// <summary>
        /// 反射调 <c>ExcelDataTool.CreateExportContext(true)</c> + <c>LoadAllExcelData(ctx,false,true,false)</c>。
        /// useSharedCache=true → ConfigBinaryWriter 把压缩 bytes 写到运行时 AssetRaw/Configs/Bytes（同格式覆盖），
        /// 同时 ctx.DataDict 持有 Excel 源数据。返回 ctx 实例（object，跨程序集无法静态引用）。
        /// </summary>
        private static object ExportCompressedViaReflection()
        {
            Type excelDataToolType = FindType("TEngine.Editor.ExcelTool.ExcelDataTool");
            if (excelDataToolType == null)
                throw new InvalidOperationException(
                    "找不到类型 TEngine.Editor.ExcelTool.ExcelDataTool（Assembly-CSharp-Editor 未加载？）");

            var createCtx = excelDataToolType.GetMethod(
                "CreateExportContext", BindingFlags.NonPublic | BindingFlags.Static);
            if (createCtx == null)
                throw new InvalidOperationException("ExcelDataTool.CreateExportContext 不可访问（反射失败）");

            object ctx = createCtx.Invoke(null, new object[] { /*useSharedCache:*/ true });

            var loadMethod = excelDataToolType.GetMethod(
                "LoadAllExcelData", BindingFlags.NonPublic | BindingFlags.Static);
            if (loadMethod == null)
                throw new InvalidOperationException("ExcelDataTool.LoadAllExcelData 不可访问（反射失败）");

            // LoadAllExcelData(ctx, buildScript:false, buildBytes:true, buildLanguage:false)
            // buildBytes=true 写运行时压缩 bytes；buildScript=false 不重写代码；buildLanguage=false 不动多语言
            loadMethod.Invoke(null, new[] { ctx, /*buildScript:*/ (object)false, /*buildBytes:*/ true, /*buildLanguage:*/ false });
            return ctx;
        }

        /// <summary>
        /// 反射拿 ctx.DataDict（Dictionary&lt;string, List&lt;ConfigData[]&gt;&gt;）。
        /// </summary>
        private static IDictionary GetDataDict(object ctx)
        {
            var ctxType = ctx.GetType();
            var prop = ctxType.GetProperty("DataDict");
            if (prop == null) return null;
            return prop.GetValue(ctx) as IDictionary;
        }

        // ---------------------------------------------------------------------
        // 单表对比
        // ---------------------------------------------------------------------

        /// <summary>
        /// 反射加载压缩版 {className}Config，全量 GetItem，与 Excel 源行逐行逐字段对比。
        /// </summary>
        private static void CompareTable(string tag, string className, IList rows, string bytesDir, TestStats stats)
        {
            // 类型解析：TEngine.{className}Config, GameProto
            Type configType = Type.GetType($"TEngine.{className}Config, {GameProtoAssembly}");
            if (configType == null)
            {
                // 未生成的表（如纯服务端/被过滤）跳过，记日志不计错误
                stats.SkippedTables.Add(className);
                return;
            }

            // bytes 路径：{className}Config.bytes（与 ConfigBinaryWriter.WriteByteFile isConfig=true 一致）
            string bytesPath = Path.Combine(bytesDir, className + "Config.bytes");
            if (!File.Exists(bytesPath))
            {
                stats.Mismatches.Add(new Mismatch(
                    className, -1, "(加载)", $"bytes 不存在: {bytesPath}（该表未导出 bytes？）", ""));
                return;
            }
            byte[] bytes = File.ReadAllBytes(bytesPath);

            // 反射加载：SetByteBuf + GetAllKeys + GetItem。失败按整体错误处理。
            object table;
            MethodInfo getItem;
            IList keys;
            Type keyType;
            if (!TryLoadConfig(configType, bytes, className, tag, stats,
                    out table, out getItem, out keys, out keyType))
            {
                return;
            }

            // 行映射：源行 rowIndex ↔ item key。源行第 0 个 ConfigData.Data 是主键串。
            // 直接按主键串查 item（key 是强类型 int/long 等）。两边主键顺序 = Excel 行顺序，先尝试按索引配对。
            int rowIndex = -1;
            foreach (var row in rows)
            {
                rowIndex++;
                var sourceRow = (Array)row; // ConfigData[]
                stats.TotalFields += sourceRow.Length;

                // 解析该行主键 → item
                var keyConfigData = ConfigDataLike.FromObject(sourceRow.GetValue(0));
                // 主键解析失败 = 该行不是有效数据行（如 "#挑战赛参与次数" 这种描述/注释行、空行）。
                // bytes 里不会有它，按非数据行跳过，不计为写读不对称。
                if (!TryResolveKey(keyType, keyConfigData.Data, out object itemKey))
                {
                    stats.SkippedRows++;
                    Debug.LogError($"{tag} 跳过非数据行 [表:{className} 行:{rowIndex}] 主键='{keyConfigData.Data}' 无法解析为 {keyType.Name}");
                    continue;
                }

                object item = getItem.Invoke(table, new[] { itemKey, /*silentIfAbsent:*/ (object)true });
                if (item == null)
                {
                    stats.Mismatches.Add(new Mismatch(
                        className, rowIndex, keyConfigData.Name,
                        $"GetItem({itemKey}) 返回 null（源行有、bytes 无——主键不对称）",
                        ""));
                    continue;
                }

                // 逐字段对比（跳过主键自身，第 0 列已用）
                var itemType = item.GetType();
                for (int c = 0; c < sourceRow.Length; c++)
                {
                    var cd = ConfigDataLike.FromObject(sourceRow.GetValue(c));
                    // 单字段异常不能拖垮整表：包 try/catch，记一条 mismatch 继续
                    try
                    {
                        CompareField(tag, className, rowIndex, cd, item, itemType, stats);
                    }
                    catch (Exception fe)
                    {
                        stats.Mismatches.Add(new Mismatch(
                            className, rowIndex, cd.Name,
                            $"字段对比抛异常: {Unwrap(fe).GetType().Name}: {Unwrap(fe).Message}",
                            $"excelData=\"{Truncate(cd.Data)}\""));
                    }
                }
            }
        }

        // ---------------------------------------------------------------------
        // 反射加载压缩版 Config（SetByteBuf + GetAllKeys + GetItem）
        // ---------------------------------------------------------------------

        /// <summary>
        /// 反射加载压缩版 Config：实例化 + SetByteBuf + GetAllKeys + 解析 GetItem。
        /// 失败时记录一个整体 mismatch 并返回 false。
        /// </summary>
        private static bool TryLoadConfig(Type configType, byte[] bytes, string className, string tag,
            TestStats stats,
            out object table, out MethodInfo getItem, out IList keys, out Type keyType)
        {
            table = null;
            getItem = null;
            keys = null;
            keyType = null;

            try
            {
                table = Activator.CreateInstance(configType);
            }
            catch (Exception e)
            {
                stats.Mismatches.Add(new Mismatch(className, -1, "(实例化)", $"实例化失败: {Unwrap(e)}", ""));
                return false;
            }

            // SetByteBuf(ByteBuf)
            var setByteBuf = configType.GetMethod("SetByteBuf", new[] { typeof(ByteBuf) });
            if (setByteBuf == null)
            {
                stats.Mismatches.Add(new Mismatch(className, -1, "(SetByteBuf)", "找不到 SetByteBuf(ByteBuf)", ""));
                return false;
            }
            setByteBuf.Invoke(table, new object[] { new ByteBuf(bytes) });

            keyType = ResolveKeyType(configType);
            if (keyType == null)
            {
                stats.Mismatches.Add(new Mismatch(className, -1, "(TKey)", "无法解析 TableBaseTemp<,> 的 TKey", ""));
                return false;
            }

            var getAllKeys = configType.GetMethod("GetAllKeys", Type.EmptyTypes);
            if (getAllKeys == null)
            {
                stats.Mismatches.Add(new Mismatch(className, -1, "(GetAllKeys)", "找不到 GetAllKeys()", ""));
                return false;
            }
            keys = (IList)getAllKeys.Invoke(table, null);
            if (keys == null)
            {
                stats.Mismatches.Add(new Mismatch(className, -1, "(GetAllKeys)", "GetAllKeys() 返回 null", ""));
                return false;
            }

            getItem = configType.GetMethod("GetItem", new[] { keyType, typeof(bool) });
            if (getItem == null)
            {
                stats.Mismatches.Add(new Mismatch(className, -1, "(GetItem)", $"找不到 GetItem({keyType.Name}, bool)", ""));
                return false;
            }
            return true;
        }

        /// <summary>
        /// 沿基类链找 <c>TableBaseTemp&lt;TKey,TItem&gt;</c>，返回 TKey 的实际类型。
        /// </summary>
        private static Type ResolveKeyType(Type configType)
        {
            for (Type t = configType; t != null && t != typeof(object); t = t.BaseType)
            {
                if (t.IsGenericType)
                {
                    var genericDef = t.GetGenericTypeDefinition();
                    if (genericDef.Name.StartsWith("TableBaseTemp", StringComparison.Ordinal))
                    {
                        var args = t.GetGenericArguments();
                        if (args.Length >= 1) return args[0];
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// 把 Excel 主键串解析成 TKey 实例（int/long/uint 等），供 GetItem 使用。
        /// </summary>
        private static bool TryResolveKey(Type keyType, string data, out object key)
        {
            key = null;
            try
            {
                if (keyType == typeof(int)) { key = int.Parse(data.Trim(), CultureInfo.InvariantCulture); return true; }
                if (keyType == typeof(uint)) { key = uint.Parse(data.Trim(), CultureInfo.InvariantCulture); return true; }
                if (keyType == typeof(long)) { key = long.Parse(data.Trim(), CultureInfo.InvariantCulture); return true; }
                if (keyType == typeof(ulong)) { key = ulong.Parse(data.Trim(), CultureInfo.InvariantCulture); return true; }
                if (keyType == typeof(short)) { key = short.Parse(data.Trim(), CultureInfo.InvariantCulture); return true; }
                if (keyType == typeof(ushort)) { key = ushort.Parse(data.Trim(), CultureInfo.InvariantCulture); return true; }
                if (keyType == typeof(byte)) { key = byte.Parse(data.Trim(), CultureInfo.InvariantCulture); return true; }
                if (keyType == typeof(string)) { key = data; return true; }
                // 兜底：反射 Parse（如 enum key）
                key = Convert.ChangeType(data.Trim(), keyType, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // ---------------------------------------------------------------------
        // 字段级对比
        // ---------------------------------------------------------------------

        /// <summary>
        /// 对单个 ConfigData（源字段）和 item 上对应字段做语义对比。
        /// 字段定位：l 类型读 item 的 {Name}Key；其它先 GetProperty(Name)，再 GetField(Name)。
        /// 对比入口：<see cref="CompareByType"/> 按 ConfigData.Type 分派。
        /// </summary>
        private static void CompareField(string tag, string className, int rowIndex,
            ConfigDataLike cd, object item, Type itemType, TestStats stats)
        {
            // 读 item 字段值
            if (!TryReadItemField(itemType, cd.Name, cd.Type, item, out object itemValue, out _))
            {
                // item 上找不到该字段（如被生成器过滤/重命名）→ 记日志，不计为字段错误（跳过）
                stats.SkippedFields.Add($"{className}.{cd.Name}");
                return;
            }

            // 把 Excel 源串解析成对象（和写入端同一入口 ReadExcel.ParseValue）
            object expected;
            try
            {
                expected = InvokeParseValue(cd.Type, cd.Data, className);
            }
            catch (Exception ex)
            {
                // ParseValue 抛异常：可能是 Excel 本身格式错误（写端也会抛，但有些路径吞掉）。
                // 记为"源数据解析失败"，不阻断其它字段。
                stats.Mismatches.Add(new Mismatch(
                    className, rowIndex, cd.Name,
                    $"源数据解析失败: ParseValue({cd.Type}, \"{Truncate(cd.Data)}\") 抛 {Unwrap(ex).GetType().Name}",
                    $"itemValue={FormatValue(itemValue)}"));
                return;
            }

            // 按类型语义对比
            if (!CompareByType(cd.Type, expected, itemValue, out string reason))
            {
                stats.MismatchFields++;
                stats.Mismatches.Add(new Mismatch(
                    className, rowIndex, cd.Name,
                    $"{reason} | 期望={FormatValue(expected)} 实际={FormatValue(itemValue)}",
                    $"excelData=\"{Truncate(cd.Data)}\""));
            }
        }

        /// <summary>
        /// 反射读 item 字段：
        /// <list type="bullet">
        /// <item>type=="l"：读 {Name}Key 属性（int 多语言 key），不是 {Name}（那是文案）。</item>
        /// <item>其它：先 GetProperty(Name)（含共享缓存字段的 getter，能拿到实际对象），再 GetField(Name)。</item>
        /// </list>
        /// </summary>
        private static bool TryReadItemField(Type itemType, string name, string type,
            object item, out object value, out string location)
        {
            value = null;
            location = null;

            // 多语言字段：读 {Name}Key
            if (type != null && type.Equals(T.LanguageType, StringComparison.OrdinalIgnoreCase))
            {
                var keyProp = itemType.GetProperty(name + "Key");
                if (keyProp != null)
                {
                    value = keyProp.GetValue(item);
                    location = keyProp.Name;
                    return true;
                }
                // 没生成 Key 属性 → 当作找不到，跳过
                location = name + "Key(未找到)";
                return false;
            }

            // 普通字段：先属性后字段
            var prop = itemType.GetProperty(name);
            if (prop != null)
            {
                value = prop.GetValue(item);
                location = prop.Name;
                return true;
            }
            var field = itemType.GetField(name);
            if (field != null)
            {
                value = field.GetValue(item);
                location = field.Name;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 按 ConfigData.Type 分派对比。返回 true=一致，false=不一致（reason 描述差异）。
        /// 复用 <see cref="CompareScalars"/> / <see cref="CompareList"/> / <see cref="CompareDictionary"/> /
        /// <see cref="CompareRewardObject"/> 等。
        /// </summary>
        private static bool CompareByType(string type, object expected, object actual, out string reason)
        {
            // 统一空值特判（"" / null / "[]" / "[[]]" → 空对象）
            if (IsEmptyLike(expected) && IsEmptyLike(actual))
            {
                reason = null;
                return true;
            }

            string lower = (type ?? "").ToLowerInvariant();

            // 自定义对象类型（值与 TEngine.Editor.ExcelTool.SupportType 镜像，
            // 但那个类在 Assembly-CSharp-Editor，本 asmdef 无法静态引用，这里用本地常量）
            if (lower == T.RewardObject) return CompareRewardObject(expected, actual, out reason);
            if (lower == T.ConditionObject) return CompareConditionObject(expected, actual, out reason);
            if (lower == T.EffectCfgObject) return CompareEffectCfgObject(expected, actual, out reason);
            if (lower == T.GradedPriceObject) return CompareGradedPriceObject(expected, actual, out reason);

            // 容器类型
            if (type != null && type.EndsWith(T.Array, StringComparison.OrdinalIgnoreCase))
                return CompareArray(expected, actual, out reason);
            if (type != null && type.StartsWith(T.List, StringComparison.OrdinalIgnoreCase))
                return CompareList(expected, actual, out reason);
            if (type != null &&
                (type.StartsWith(T.Dictionary, StringComparison.OrdinalIgnoreCase) ||
                 type.StartsWith(T.DictionaryFull, StringComparison.OrdinalIgnoreCase)))
                return CompareDictionary(expected, actual, out reason);
            if (type != null && type.StartsWith(T.ValueTuple, StringComparison.OrdinalIgnoreCase))
                return CompareValueTuple(expected, actual, out reason);

            // 标量（含 int/uint/long/short/byte/bool/float/double/string/l 等）
            return CompareScalars(expected, actual, out reason);
        }

        /// <summary>
        /// 按"值运行时类型"递归分派对比（用于容器内未知类型的元素）。
        /// 与 <see cref="CompareByType"/> 区别：后者按 ConfigData.Type（类型字符串）分派，
        /// 而本方法用于 CompareDictionary/CompareList 的元素——只知道值本身，没有类型字符串。
        /// 优先级：自定义对象（RewardObject/ConditionObject/EffectCfgObject/GradedPriceObject）
        /// → IList（嵌套容器，递归 CompareList）→ 标量 CompareScalars。
        /// </summary>
        private static bool CompareValueRecursive(object expected, object actual, out string reason)
        {
            // 自定义对象优先（避免 RewardObject 等落到 Equals 兜底报"对象不相等"）
            if (expected is RewardObject || actual is RewardObject)
                return CompareRewardObject(expected, actual, out reason);
            if (expected is ConditionObject || actual is ConditionObject)
                return CompareConditionObject(expected, actual, out reason);
            if (expected is EffectCfgObject || actual is EffectCfgObject)
                return CompareEffectCfgObject(expected, actual, out reason);
            if (expected is GradedPriceObject || actual is GradedPriceObject)
                return CompareGradedPriceObject(expected, actual, out reason);

            // 嵌套容器
            if (expected is IList eList && actual is IList aList)
                return CompareList(eList, aList, out reason);

            // 标量
            return CompareScalars(expected, actual, out reason);
        }

        // ---- 标量对比 -------------------------------------------------------

        /// <summary>
        /// 标量对比：优先 Equals；数值类用 Convert.ToInt64 容差（int.Parse("0")==0、0L==0 等）；
        /// 字符串用序相等；浮点用 Mathf.Approximately 容差。
        /// </summary>
        private static bool CompareScalars(object expected, object actual, out string reason)
        {
            if (expected == null && actual == null) { reason = null; return true; }
            if (expected == null || actual == null)
            {
                reason = "一方为 null";
                return false;
            }

            // 字符串
            if (expected is string es && actual is string as_)
            {
                if (string.Equals(es, as_, StringComparison.Ordinal)) { reason = null; return true; }
                reason = "字符串不一致";
                return false;
            }

            // 浮点（float/double）
            if (expected is float ef)
            {
                if (actual is float af && Mathf.Approximately(ef, af)) { reason = null; return true; }
                if (actual is double ad && Math.Abs((double)ef - ad) < 1e-5) { reason = null; return true; }
                reason = "float 不一致";
                return false;
            }
            if (expected is double ed)
            {
                if (actual is double ad2 && Math.Abs(ed - ad2) < 1e-10) { reason = null; return true; }
                if (actual is float af2 && Math.Abs(ed - af2) < 1e-5) { reason = null; return true; }
                reason = "double 不一致";
                return false;
            }

            // bool
            if (expected is bool eb)
            {
                if (actual is bool ab && eb == ab) { reason = null; return true; }
                reason = "bool 不一致";
                return false;
            }

            // 数值（int/uint/long/short/byte 等）：统一转 long 比较，规避 int vs long Equals 失败
            if (IsNumeric(expected) && IsNumeric(actual))
            {
                if (Convert.ToInt64(expected, CultureInfo.InvariantCulture) ==
                    Convert.ToInt64(actual, CultureInfo.InvariantCulture))
                {
                    reason = null;
                    return true;
                }
                reason = "数值不一致";
                return false;
            }

            // 兜底：Equals
            if (expected.Equals(actual)) { reason = null; return true; }
            if (actual.Equals(expected)) { reason = null; return true; }
            reason = "对象不相等";
            return false;
        }

        // ---- 数组对比 -------------------------------------------------------

        /// <summary>
        /// 数组对比：item 上是 int[]（等），ParseValue(ArrayParser) 也返回 Array。逐元素比。
        /// </summary>
        private static bool CompareArray(object expected, object actual, out string reason)
        {
            var expList = AsList(expected);
            var actList = AsList(actual);
            if (expList.Count != actList.Count)
            {
                reason = $"数组长度不一致 (期望 {expList.Count}, 实际 {actList.Count})";
                return false;
            }
            for (int i = 0; i < expList.Count; i++)
            {
                if (!CompareScalars(expList[i], actList[i], out reason))
                {
                    reason = $"数组第 {i} 个元素: {reason}";
                    return false;
                }
            }
            reason = null;
            return true;
        }

        // ---- List 对比（支持嵌套） ------------------------------------------

        /// <summary>
        /// List 对比：逐元素比；元素本身可能是 List（嵌套 list&lt;list&lt;int&gt;&gt;）或标量。
        /// 顺序敏感。
        /// </summary>
        private static bool CompareList(object expected, object actual, out string reason)
        {
            var expList = AsList(expected);
            var actList = AsList(actual);
            if (expList.Count != actList.Count)
            {
                reason = $"List 长度不一致 (期望 {expList.Count}, 实际 {actList.Count})";
                return false;
            }
            for (int i = 0; i < expList.Count; i++)
            {
                object e = expList[i];
                object a = actList[i];
                if (!CompareValueRecursive(e, a, out reason))
                {
                    reason = $"List 第 {i} 个元素: {reason}";
                    return false;
                }
            }
            reason = null;
            return true;
        }

        // ---- Dictionary 对比 ------------------------------------------------

        /// <summary>
        /// Dictionary 对比：键数 + 逐键值；值可能是容器（递归 CompareScalars 容量有限，
        /// 复杂值先用 Count 比对，标量/数值逐项比）。
        /// </summary>
        private static bool CompareDictionary(object expected, object actual, out string reason)
        {
            var expDict = AsDictionary(expected);
            var actDict = AsDictionary(actual);
            if (expDict.Count != actDict.Count)
            {
                reason = $"Dictionary 键数不一致 (期望 {expDict.Count}, 实际 {actDict.Count})";
                return false;
            }
            foreach (var kv in expDict)
            {
                if (!actDict.ContainsKey(kv.Key))
                {
                    reason = $"缺少键 {kv.Key}";
                    return false;
                }
                object e = kv.Value;
                object a = actDict[kv.Key];
                if (!CompareValueRecursive(e, a, out reason)) { reason = $"键 {kv.Key}: {reason}"; return false; }
            }
            reason = null;
            return true;
        }

        // ---- ValueTuple 对比 ------------------------------------------------

        /// <summary>
        /// ValueTuple 对比：反射 Item1/Item2... 逐项比（标量）。
        /// </summary>
        private static bool CompareValueTuple(object expected, object actual, out string reason)
        {
            if (expected == null || actual == null)
            {
                reason = "ValueTuple 一方为 null";
                return expected == null && actual == null;
            }
            var expFields = expected.GetType().GetFields();
            var actFields = actual.GetType().GetFields();
            if (expFields.Length != actFields.Length)
            {
                reason = $"ValueTuple 元数不一致 (期望 {expFields.Length}, 实际 {actFields.Length})";
                return false;
            }
            for (int i = 0; i < expFields.Length; i++)
            {
                object e = expFields[i].GetValue(expected);
                object a = actFields[i].GetValue(actual);
                if (!CompareScalars(e, a, out reason)) { reason = $"{expFields[i].Name}: {reason}"; return false; }
            }
            reason = null;
            return true;
        }

        // ---- RewardObject 对比 ----------------------------------------------

        /// <summary>
        /// RewardObject 对比。
        /// expected（ParseValue("RewardObject",data)）= List&lt;List&lt;long&gt;&gt;，每行 [RewardType, CfgId, Amount]。
        /// actual（item.rewards）= RewardObject，.Items 是 List&lt;RewardDataItem&gt;（RewardType byte / CfgId int / Amount long）。
        /// 顺序敏感：写入端不排序，读取端也不排序。
        /// </summary>
        private static bool CompareRewardObject(object expected, object actual, out string reason)
        {
            // 空特判
            var expRows = AsList(expected);
            if (!(actual is RewardObject ro))
            {
                reason = $"实际值不是 RewardObject ({actual?.GetType().Name})";
                return false;
            }
            var items = ro.Items;
            if (expRows.Count == 0 && items.Count == 0) { reason = null; return true; }

            // RewardObject ctor 只收 size>=3 的条目（[rewardType,cfgId,amount]），
            // 空/残缺条目（如 [[]] 解析出的 size<3 子list）会被丢弃。
            // 期望侧同样过滤掉 <3 元素的条目，保证对比口径与读取端一致。
            var expValid = new List<IList>();
            foreach (var r in expRows)
            {
                var row = AsList(r);
                if (row.Count >= 3) expValid.Add(row);
            }

            if (expValid.Count != items.Count)
            {
                reason = $"RewardObject 条目数不一致 (期望 {expValid.Count}, 实际 {items.Count})";
                return false;
            }
            for (int i = 0; i < expValid.Count; i++)
            {
                var expRow = expValid[i];
                var item = items[i];
                if (!SameNum(expRow[0], item.RewardType) ||
                    !SameNum(expRow[1], item.CfgId) ||
                    !SameNum(expRow[2], item.Amount))
                {
                    reason = $"RewardObject 第 {i} 行不一致 " +
                             $"(期望 [{Fmt(expRow[0])},{Fmt(expRow[1])},{Fmt(expRow[2])}], " +
                             $"实际 [{item.RewardType},{item.CfgId},{item.Amount}])";
                    return false;
                }
            }
            reason = null;
            return true;
        }

        // ---- ConditionObject 对比 -------------------------------------------

        /// <summary>
        /// ConditionObject 对比。
        /// expected（ParseValue）= List&lt;List&lt;string&gt;&gt;，每行 [ConditionType, param1, param2, ...]。
        /// actual（item）= ConditionObject，.ItemList 是 List&lt;ConditionItem&gt;（ConditionType + ParamList）。
        /// 顺序敏感。
        /// </summary>
        private static bool CompareConditionObject(object expected, object actual, out string reason)
        {
            var expRows = AsList(expected);
            if (!(actual is ConditionObject co))
            {
                reason = $"实际值不是 ConditionObject ({actual?.GetType().Name})";
                return false;
            }
            var items = co.ItemList;
            if (expRows.Count == 0 && items.Count == 0) { reason = null; return true; }

            // ConditionObject ctor 经 ConditionItem.Of 只收 Count>=1 的条目（空条目返回 null 被丢弃），
            // 期望侧同样过滤掉空条目，保证对比口径与读取端一致。
            var expValid = new List<IList>();
            foreach (var r in expRows)
            {
                var row = AsList(r);
                if (row.Count >= 1) expValid.Add(row);
            }

            if (expValid.Count != items.Count)
            {
                reason = $"ConditionObject 条目数不一致 (期望 {expValid.Count}, 实际 {items.Count})";
                return false;
            }
            for (int i = 0; i < expValid.Count; i++)
            {
                var expRow = expValid[i].Cast<string>().ToList();
                var item = items[i];
                // expRow[0] = ConditionType, expRow[1..] = ParamList
                // 期望来自 ParseElements（保留引号和元素间空白），实际 ConditionItem.Of 对 ConditionType 去引号+Trim，
                // 对 string 元素比较前统一去引号+Trim，避免 "\"user_level\"" vs "user_level" 或 trailing space 误报。
                string expCondType = Unquote(expRow.Count > 0 ? expRow[0] : "").Trim();
                if (!string.Equals(expCondType, Unquote(item.ConditionType).Trim(), StringComparison.Ordinal))
                {
                    reason = $"ConditionObject 第 {i} 行 ConditionType 不一致 " +
                             $"(期望 '{expCondType}', 实际 '{Unquote(item.ConditionType).Trim()}')";
                    return false;
                }
                var expParams = expRow.Skip(1).ToList();
                if (expParams.Count != item.ParamList.Count)
                {
                    reason = $"ConditionObject 第 {i} 行 ParamList 长度不一致 " +
                             $"(期望 {expParams.Count}, 实际 {item.ParamList.Count})";
                    return false;
                }
                for (int j = 0; j < expParams.Count; j++)
                {
                    string ep = Unquote(expParams[j]).Trim();
                    string ap = Unquote(item.ParamList[j]).Trim();
                    if (!string.Equals(ep, ap, StringComparison.Ordinal))
                    {
                        reason = $"ConditionObject 第 {i} 行 ParamList[{j}] 不一致 " +
                                 $"(期望 '{ep}', 实际 '{ap}')";
                        return false;
                    }
                }
            }
            reason = null;
            return true;
        }

        // ---- EffectCfgObject 对比 -------------------------------------------

        /// <summary>
        /// EffectCfgObject 对比。
        /// expected（ParseValue）= List&lt;List&lt;string&gt;&gt;（单层，ObjectParser 把所有 element 收进一个 innerList），
        /// 即整个 EffectCfgObject 当成一个 EffectCfgItem 的 rawTextList。
        /// actual（item）= EffectCfgObject，.ItemList[0].RawData = 同样 rawTextList。
        /// 对比 ItemList.Count + 第一个 item 的 RawData 逐元素。
        /// </summary>
        private static bool CompareEffectCfgObject(object expected, object actual, out string reason)
        {
            var expRows = AsList(expected);
            if (!(actual is EffectCfgObject eo))
            {
                reason = $"实际值不是 EffectCfgObject ({actual?.GetType().Name})";
                return false;
            }
            var items = eo.ItemList;
            // 空特判
            if (expRows.Count == 0 && items.Count == 0) { reason = null; return true; }

            // ParseValue 的 EffectCfgObject 结构：[[effectType, paramListStr, param2Str, param3Str]]
            // 即外层只有 1 行，内层是该 item 的 rawTextList。
            if (expRows.Count != 1)
            {
                // 不对称：直接报 Count
                reason = $"EffectCfgObject 解析行数 !=1 (期望 {expRows.Count})";
                return false;
            }
            var expRaw = AsList(expRows[0]).Cast<object>().Select(o => o?.ToString()).ToList();

            if (items.Count == 0)
            {
                // 写入侧非空，读取侧空 → 不一致（除非写入侧 raw 全空）
                if (expRaw.All(string.IsNullOrEmpty)) { reason = null; return true; }
                reason = "EffectCfgObject 实际为空，期望非空";
                return false;
            }

            // EffectCfgItem.Of 的 rawTextList[0] 是 EffectType（带引号会被 trim）。
            // 期望来自 ParseElements（保留引号），实际 RawData 来自 ReadString（保留写入时的引号）。
            // 两边都是 string，对 string 元素比较前统一去引号，避免引号差异误报。
            var actRaw = items[0].RawData ?? new List<string>();
            if (expRaw.Count != actRaw.Count)
            {
                reason = $"EffectCfgObject rawTextList 长度不一致 (期望 {expRaw.Count}, 实际 {actRaw.Count})";
                return false;
            }
            for (int i = 0; i < expRaw.Count; i++)
            {
                string e = Unquote(expRaw[i] ?? "");
                string a = Unquote(actRaw[i] ?? "");
                if (!string.Equals(e, a, StringComparison.Ordinal))
                {
                    reason = $"EffectCfgObject rawTextList[{i}] 不一致 (期望 '{e}', 实际 '{a}')";
                    return false;
                }
            }
            reason = null;
            return true;
        }

        // ---- GradedPriceObject 对比 -----------------------------------------

        /// <summary>
        /// GradedPriceObject 对比。
        /// expected（ParseValue）= List&lt;List&lt;long&gt;&gt;，每行 [rewardType, cfgId, amount, gradeTimes]。
        /// actual（item）= GradedPriceObject，ctor 读取后 m_items.Sort(按 GradeTimes)，
        /// 所以顺序可能和 Excel 不同——用多集（key=gradeTimes）匹配，避免误报。
        /// </summary>
        private static bool CompareGradedPriceObject(object expected, object actual, out string reason)
        {
            var expRows = AsList(expected);
            if (!(actual is GradedPriceObject gp))
            {
                reason = $"实际值不是 GradedPriceObject ({actual?.GetType().Name})";
                return false;
            }
            // 用反射拿 m_items（私有），转 GradedPriceDataItem 列表
            var itemsField = typeof(GradedPriceObject).GetField("m_items",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var items = (IList)itemsField.GetValue(gp);
            if (expRows.Count == 0 && items.Count == 0) { reason = null; return true; }
            if (expRows.Count != items.Count)
            {
                reason = $"GradedPriceObject 条目数不一致 (期望 {expRows.Count}, 实际 {items.Count})";
                return false;
            }

            // 多集匹配：按 gradeTimes 索引，逐条比对 rewardType/cfgId/amount
            var byGrade = new Dictionary<long, List<object>>();
            foreach (var it in items)
            {
                long gt = Convert.ToInt64(
                    it.GetType().GetField("GradeTimes").GetValue(it),
                    CultureInfo.InvariantCulture);
                if (!byGrade.ContainsKey(gt)) byGrade[gt] = new List<object>();
                byGrade[gt].Add(it);
            }
            foreach (var rowObj in expRows)
            {
                var row = AsList(rowObj);
                if (row.Count < 4)
                {
                    reason = $"GradedPriceObject 行字段数 <4 ({row.Count})";
                    return false;
                }
                long grade = Convert.ToInt64(row[3], CultureInfo.InvariantCulture);
                if (!byGrade.TryGetValue(grade, out var bucket) || bucket.Count == 0)
                {
                    reason = $"GradedPriceObject 找不到 gradeTimes={grade} 的条目";
                    return false;
                }
                var it = bucket[0];
                bucket.RemoveAt(0);
                var rewardItem = it.GetType().GetField("RewardItem").GetValue(it); // RewardDataItem
                if (!SameNum(row[0], rewardItem.GetType().GetField("RewardType").GetValue(rewardItem)) ||
                    !SameNum(row[1], rewardItem.GetType().GetField("CfgId").GetValue(rewardItem)) ||
                    !SameNum(row[2], rewardItem.GetType().GetField("Amount").GetValue(rewardItem)))
                {
                    reason = $"GradedPriceObject gradeTimes={grade} 行不一致 " +
                             $"(期望 [{Fmt(row[0])},{Fmt(row[1])},{Fmt(row[2])}], " +
                             $"实际 [{rewardItem.GetType().GetField("RewardType").GetValue(rewardItem)}," +
                             $"{rewardItem.GetType().GetField("CfgId").GetValue(rewardItem)}," +
                             $"{rewardItem.GetType().GetField("Amount").GetValue(rewardItem)}])";
                    return false;
                }
            }
            reason = null;
            return true;
        }

        // ---------------------------------------------------------------------
        // 辅助：ParseValue 反射 / 空值判定 / 数值转换 / 格式化
        // ---------------------------------------------------------------------

        /// <summary>
        /// 反射调 <c>ReadExcel.ParseValue(type, data, className)</c>。
        /// 签名：<c>ParseValue(string type, string data, string classname, ExcelExportResult result=null, ...)</c>，
        /// 后续参数全 null（与写入端 ConfigBinaryWriter 调用一致）。
        /// </summary>
        private static object InvokeParseValue(string type, string data, string className)
        {
            Type readExcelType = FindType("TEngine.Editor.ExcelTool.ReadExcel");
            if (readExcelType == null)
                throw new InvalidOperationException("找不到 ReadExcel 类型");

            // ReadExcel.ParseValue 实际签名有可选参数：
            //   ParseValue(string type, string data, string classname, ExcelExportResult result=null,
            //              string filePath=null, string sheetName=null, int row=-1, int col=-1)
            // 用 GetMethod(name, Type[]) 对带可选参数的方法匹配不稳定（按形参数量匹配），
            // 这里枚举所有同名方法，挑前 3 个形参都是 string 的那个。
            MethodInfo method = null;
            foreach (var m in readExcelType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != "ParseValue") continue;
                var ps = m.GetParameters();
                if (ps.Length >= 3 &&
                    ps[0].ParameterType == typeof(string) &&
                    ps[1].ParameterType == typeof(string) &&
                    ps[2].ParameterType == typeof(string))
                {
                    method = m;
                    break;
                }
            }
            if (method == null)
                throw new InvalidOperationException("找不到 ReadExcel.ParseValue(string,string,string,...) 签名");

            // Invoke 不允许省略可选参数（会抛参数数不匹配），必须按形参数组全填。
            // result/location 全填 null/-1（与写入端 ConfigBinaryWriter.WriteKey 的调用一致）。
            var paramCount = method.GetParameters().Length;
            var args = new object[paramCount];
            args[0] = type;
            args[1] = data ?? "";
            args[2] = className ?? "";
            for (int i = 3; i < paramCount; i++)
            {
                args[i] = method.GetParameters()[i].ParameterType == typeof(int) ? (object)(-1) : null;
            }
            return method.Invoke(null, args);
        }

        /// <summary>按全名在所有已加载程序集中查找类型。</summary>
        private static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(fullName);
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>展开 TargetInvocationException 取 InnerException。</summary>
        private static Exception Unwrap(Exception e)
            => e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;

        /// <summary>
        /// 空值判定：null / "" / "[]" / "[[]]" / "[[ ]]" 之类的空集合 → 视为空对象。
        /// 注意只对原始 string/空集合触发，已解析的对象（如空 List）也判定为空。
        /// </summary>
        private static bool IsEmptyLike(object o)
        {
            if (o == null) return true;
            if (o is string s)
            {
                var t = s.Trim();
                if (t.Length == 0) return true;
                if (t == "[]") return true;
                if (t == "[[]]") return true;
                if (t == "[[ ]]") return true;
                return false;
            }
            if (o is ICollection c && c.Count == 0) return true;
            if (o is IDictionary d && d.Count == 0) return true;
            // 自定义空对象（RewardObject/ConditionObject 等）：Items/ItemList 为空
            if (o is RewardObject ro) return ro.Items == null || ro.Items.Count == 0;
            if (o is ConditionObject co) return co.ItemList == null || co.ItemList.Count == 0;
            if (o is EffectCfgObject eo) return eo.ItemList == null || eo.ItemList.Count == 0;
            // GradedPriceObject 没有 public Items → 用 IsNullOrEmpty 静态方法
            if (o is GradedPriceObject gp) return GradedPriceObject.IsNullOrEmpty(gp);
            return false;
        }

        /// <summary>IsNumeric：数值类型判定（含枚举返回 false）。</summary>
        private static bool IsNumeric(object o)
        {
            switch (o)
            {
                case int _:
                case uint _:
                case long _:
                case ulong _:
                case short _:
                case ushort _:
                case byte _:
                case sbyte _:
                case float _:
                case double _:
                case decimal _:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>SameNum：两个值转 long 后是否相等（容差 byte/int/long）。</summary>
        private static bool SameNum(object a, object b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (!IsNumeric(a) || !IsNumeric(b)) return false;
            return Convert.ToInt64(a, CultureInfo.InvariantCulture) ==
                   Convert.ToInt64(b, CultureInfo.InvariantCulture);
        }

        /// <summary>Fmt：格式化单个值（数值直接、string 加引号截断）。</summary>
        private static string Fmt(object o)
        {
            if (o == null) return "null";
            return o is string s ? "\"" + Truncate(s) + "\"" : Convert.ToString(o, CultureInfo.InvariantCulture);
        }

        /// <summary>把任意 IList/IEnumerable/单个值转 List&lt;object&gt;（便于下标访问）。</summary>
        private static List<object> AsList(object o)
        {
            if (o == null) return new List<object>();
            if (o is IList il) return il.Cast<object>().ToList();
            if (o is IEnumerable ie) return ie.Cast<object>().ToList();
            return new List<object> { o };
        }

        /// <summary>把任意 IDictionary 转 Dictionary&lt;object,object&gt;。</summary>
        private static Dictionary<object, object> AsDictionary(object o)
        {
            var dict = new Dictionary<object, object>();
            if (o is IDictionary id)
            {
                foreach (DictionaryEntry kv in id) dict[kv.Key] = kv.Value;
            }
            return dict;
        }

        /// <summary>FormatValue：给 mismatch 日志格式化一个值（类型 + 截断内容）。</summary>
        private static string FormatValue(object o)
        {
            if (o == null) return "null";
            if (o is RewardObject ro) return $"RewardObject({ro.Items?.Count ?? 0} items)";
            if (o is ConditionObject co) return $"ConditionObject({co.ItemList?.Count ?? 0} items)";
            if (o is EffectCfgObject eo) return $"EffectCfgObject({eo.ItemList?.Count ?? 0} items)";
            if (o is GradedPriceObject) return "GradedPriceObject";
            if (o is IList il) return $"[{il.Count}]";
            if (o is string s) return "\"" + Truncate(s) + "\"";
            return Truncate(Convert.ToString(o, CultureInfo.InvariantCulture) ?? "");
        }

        /// <summary>Truncate：截断长字符串，避免日志爆炸。</summary>
        private static string Truncate(string s, int max = 60)
        {
            if (s == null) return "";
            // 压平换行，避免日志多行
            s = s.Replace("\n", "\\n").Replace("\r", "");
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }

        /// <summary>
        /// Unquote：去掉 string 值首尾的 '"'（及首尾空白）。
        /// 用于 ConditionObject/EffectCfgObject 的 string 元素对比——
        /// ParseElements 保留引号，而 ConditionItem.Of/EffectCfgItem.Of 读取时去引号，
        /// 两边不一致 → 统一去引号后比，避免 "\"x\"" vs "x" 误报。
        /// </summary>
        private static string Unquote(string s)
        {
            if (s == null) return "";
            return s.Trim().Trim('"');
        }

        // ---------------------------------------------------------------------
        // 汇总
        // ---------------------------------------------------------------------

        private static void PrintSummary(string tag, TestStats stats)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{tag} 往返测试完成: {stats.TotalTables}表 {stats.TotalRows}行 {stats.TotalFields}字段, " +
                          $"{stats.Mismatches.Count}处不一致" +
                          (stats.SkippedTables.Count > 0 ? $"，{stats.SkippedTables.Count}表跳过" : "") +
                          (stats.SkippedFields.Count > 0 ? $"，{stats.SkippedFields.Count}字段跳过" : "") +
                          (stats.SkippedRows > 0 ? $"，{stats.SkippedRows}非数据行跳过" : "") + "。");

            if (stats.SkippedTables.Count > 0)
                sb.AppendLine("  跳过的表(类型未找到/未生成): " + string.Join(", ", stats.SkippedTables.Take(50)));

            if (stats.Mismatches.Count == 0)
            {
                Debug.Log(sb.ToString().TrimEnd() + " <color=green>全部通过</color>");
                return;
            }

            // 不一致明细：分类型聚合，避免刷屏。最多列 100 条。
            sb.AppendLine("  不一致明细(最多100条):");
            int shown = 0;
            foreach (var m in stats.Mismatches)
            {
                if (shown++ >= 100) { sb.AppendLine("  ... (剩余 " + (stats.Mismatches.Count - 100) + " 条省略)"); break; }
                sb.AppendLine($"  [表:{m.Class} 行:{m.Row} 字段:{m.Field}] {m.Reason}");
            }
            Debug.LogError(sb.ToString().TrimEnd());
        }

        // ---------------------------------------------------------------------
        // 内部数据结构
        // ---------------------------------------------------------------------

        /// <summary>
        /// ConfigData 的轻量反射视图。
        /// ConfigData 在 Assembly-CSharp-Editor（public string Type/Name/Data），
        /// 跨程序集不能静态引用，用反射读。这里包一层简化访问。
        /// </summary>
        private struct ConfigDataLike
        {
            public readonly string Type;
            public readonly string Name;
            public readonly string Data;
            public ConfigDataLike(string type, string name, string data) { Type = type; Name = name; Data = data; }

            /// <summary>
            /// 从（来自另一个程序集的）ConfigData 实例反射读 Type/Name/Data。
            /// 不能用 implicit operator：从 object 强转 struct 是 unbox，运行时不会触发用户转换，
            /// 会直接抛 InvalidCastException。
            /// </summary>
            public static ConfigDataLike FromObject(object cd)
            {
                if (cd == null) return default;
                var t = cd.GetType();
                return new ConfigDataLike(
                    (string)t.GetField("Type").GetValue(cd),
                    (string)t.GetField("Name").GetValue(cd),
                    (string)t.GetField("Data").GetValue(cd));
            }
        }

        private sealed class Mismatch
        {
            public string Class;
            public int Row;
            public string Field;
            public string Reason;
            public string Detail;
            public Mismatch(string cls, int row, string field, string reason, string detail)
            { Class = cls; Row = row; Field = field; Reason = reason; Detail = detail; }
        }

        private sealed class TestStats
        {
            public int TotalTables;
            public int TotalRows;
            public int TotalFields;
            public int MismatchFields;
            public int SkippedRows;
            public readonly List<Mismatch> Mismatches = new List<Mismatch>();
            public readonly List<string> SkippedTables = new List<string>();
            public readonly List<string> SkippedFields = new List<string>();
        }

        /// <summary>
        /// 配置表类型字符串常量的本地镜像（小写）。
        /// <c>TEngine.Editor.ExcelTool.SupportType</c> 在 Assembly-CSharp-Editor，本 asmdef 无法静态引用，
        /// 这里直接镜像其常量值（值与 SupportType 一一对应，已 ToLowerInvariant）。
        /// </summary>
        private static class T
        {
            // 自定义对象类型（原值大小写敏感，这里存小写用于与 lower 比较）
            public const string RewardObject = "rewardobject";
            public const string ConditionObject = "conditionobject";
            public const string EffectCfgObject = "effectcfgobject";
            public const string GradedPriceObject = "gradedpriceobject";
            // 容器类型前缀/后缀（与原值一致，StartsWith/EndsWith 用 OrdinalIgnoreCase）
            public const string Array = "[]";
            public const string List = "list<";
            public const string Dictionary = "dict<";
            public const string DictionaryFull = "dictionary<";
            public const string ValueTuple = "valuetuple<";
            // 多语言类型（用于字段读取分支）
            public const string LanguageType = "l";
        }
    }
}
