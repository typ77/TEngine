using System.Collections.Generic;
using System.IO;
using System;
using System.Linq;
using UnityEngine;
using UnityEditor;


namespace TEngine.Editor.ExcelTool
{
    public class ExcelDataTool : ScriptableObject
    {
        private const string Label_Labels = "##lb-labels##";    //标签
        private const string Label_Keys = "##lb-keys##";        //类型
        private const string Label_Names = "##lb-names##";      //字段名
        private const string Label_Row = "##lb-row##";          //忽略行标识
        private const string Label_Target = "##lb-target##";    //导出平台
        private const string Label_Client = "c";    //客户端
        private const string Label_Server = "s";    //服务端
        private const string Label_Language = "l";  //多语言

        /// <summary>
        /// 无共享缓存版类（XxxItemUncompressed/XxxConfigUncompressed）的输出目录。
        /// 位于 Editor/ExcelTool/Report/Generated，被 TEngine.Editor.ExcelTool.Report asmdef 收纳，
        /// 仅 Editor-only 程序集编译，不入运行时 GameProto 程序集。
        /// </summary>
        private const string UncompressedScriptFolder = "Editor/ExcelTool/Report/Generated";

        /// <summary>
        /// 孤儿清扫显式保护白名单。
        /// 这些表当前在表仓缺失 sheet，但仍有代码/平台链路引用其生成类——把它们加进来可避免被
        /// 「清理孤儿配置代码(.cs)」误删。本项目暂无此类表，集合保持为空；
        /// 待补表或下线后源项目式条目应从此集合移除。
        /// </summary>
        internal static readonly HashSet<string> ProtectedOrphanStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
        };

        /// <summary>
        /// 原子替换目标文件。目标存在时走 File.Replace（备份名 *.old.tmp 在 finally 删除）；
        /// 目标不存在（新表/新文件）时走 File.Move。
        /// </summary>
        internal static void AtomicReplaceFile(string tempPath, string finalPath)
        {
            string backupPath = finalPath + ".old.tmp";
            try
            {
                if (File.Exists(finalPath))
                {
                    File.Replace(tempPath, finalPath, backupPath);
                }
                else
                {
                    File.Move(tempPath, finalPath);
                }
            }
            finally
            {
                if (File.Exists(backupPath))
                {
                    try { File.Delete(backupPath); } catch { }
                }
            }
        }

        /// <summary>
        /// 清理单次导表状态，防止跨次导出污染
        /// </summary>
        private static void ClearExportState(ExcelExportContext ctx)
        {
            ctx.DataDict.Clear();
            ctx.ClassDictInfo.Clear();
            ctx.ClassIndexType.Clear();
            ctx.SharedCacheInfos.Clear();
            ctx.CompoundIndexes.Clear();
            ctx.LocalizationService.Clear();
            ctx.Result.Reset();
            ReadExcel.ClearTypeCache();
        }

        private static void ShowFileProgress(int fileIndex, int total, string fileName)
        {
            var progress = (float)fileIndex / total;
            EditorUtility.DisplayProgressBar("导表进度", $"正在读取: {fileName} ({fileIndex}/{total})", progress);
        }

        #region Menu接口

        private static ExcelExportContext CreateExportContext(bool useSharedCache)
        {
            var inputPath = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigTablePath);
            var outputPath = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigOutPutPath);
            var languagePath = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigLanguagePath, "Localization.xlsx");
            return new ExcelExportContext(inputPath, outputPath, languagePath, useSharedCache);
        }

        /// <summary>
        /// 统一导出全部数据的私有入口，合并 ReLoadExcelData 和 BuildConfigBytes 的公共逻辑。
        /// 仅自动清扫孤儿 bytes，不自动清扫 .cs 代码文件（.cs 可能被业务/#if 引用，由独立菜单清理）。
        /// </summary>
        private static void ExportAll(bool useSharedCache)
            => ExportAllCore(useSharedCache, showDialogs: true, sweepBytesOrphans: true, sweepCodeOrphans: false);

        /// <summary>
        /// AI/自动化专用：全量导出（不弹任何模态对话框），返回结果对象可编程断言。
        /// 走三阶段解耦（Write-All -> Gate J -> Sweep Bytes），不自动清扫 .cs 代码文件。
        /// </summary>
        public static ExcelExportResult ExportAllSilent(bool useSharedCache = true)
            => ExportAllCore(useSharedCache, showDialogs: false, sweepBytesOrphans: true, sweepCodeOrphans: false);

        private static ExcelExportResult ExportAllCore(bool useSharedCache, bool showDialogs, bool sweepBytesOrphans, bool sweepCodeOrphans)
        {
            var ctx = CreateExportContext(useSharedCache);
            ctx.ShowDialogs = showDialogs;
            try
            {
                LoadAllExcelDataCore(
                    ctx,
                    buildScript: true,
                    buildBytes: true,
                    buildLanguage: true,
                    sweepBytesOrphans: sweepBytesOrphans,
                    sweepCodeOrphans: sweepCodeOrphans);
            }
            catch (Exception e)
            {
                ctx.Result.Error(e.ToString());
                Log.Error("[ExportAllCore] 全量导出异常中止，已跳过孤儿清扫: {0}", e);
            }
            finally
            {
                ctx.Result.TableCount = ctx.DataDict.Count;
                ctx.Result.GeneratedFileCount = ctx.DataDict.Count;
                ctx.Result.LogAllToConsole();
                if (showDialogs)
                {
                    ctx.Result.ShowDialog();
                }
            }
            return ctx.Result;
        }

        //[MenuItem("Tools/配置表工具/生成全部数据", false, 301)]
        //public static void ReLoadExcelData() => ExportAll(useSharedCache: false);

        [MenuItem("Tools/配置表工具/生成全部数据(数据压缩)", false, 303)]
        public static void BuildConfigBytes() => ExportAll(useSharedCache: true);

        [MenuItem("Tools/配置表工具/清理孤儿配置代码(.cs)", false, 304)]
        public static void CleanOrphanConfigCode() => SweepOrphanCodeCore(showDialogs: true);

        /// <summary>
        /// AI/自动化专用：独立清理孤儿配置代码(.cs)并同步收缩注册表（不弹模态确认窗）。
        /// </summary>
        public static ExcelExportResult CleanOrphanConfigCodeSilent() => SweepOrphanCodeCore(showDialogs: false);

        private static ExcelExportResult SweepOrphanCodeCore(bool showDialogs)
        {
            var ctx = CreateExportContext(useSharedCache: true);
            ctx.ShowDialogs = showDialogs;
            try
            {
                ClearExportState(ctx);
                bool loadOk = LoadExcelData(ctx);
                if (!loadOk || ctx.DataDict.Count == 0 || ctx.Result.HasErrors)
                {
                    if (loadOk && ctx.DataDict.Count == 0)
                    {
                        ctx.Result.Error("未解析出任何有效配置表（DataDict 为空），已中止孤儿代码清理");
                    }
                    Log.Error("[CleanOrphanConfigCode] 加载失败或存在错误，已中止孤儿代码清理。");
                    return ctx.Result;
                }

                var keepStems = new HashSet<string>(ctx.DataDict.Keys.Where(k => !string.IsNullOrEmpty(k)), StringComparer.OrdinalIgnoreCase);
                var scriptFolder = Path.Combine(Application.dataPath, ExcelExportContext.ScriptFolder);
                var uncFolder = Path.Combine(Application.dataPath, UncompressedScriptFolder);
                var gameCandidates = CollectOrphanCodeCandidates(scriptFolder, keepStems, new[] { "Config.cs", "Item.cs" });
                var uncCandidates = CollectOrphanCodeCandidates(uncFolder, keepStems, new[] { "Uncompressed.cs" });
                var allCandidates = new List<string>(gameCandidates.Count + uncCandidates.Count);
                allCandidates.AddRange(gameCandidates);
                allCandidates.AddRange(uncCandidates);

                if (allCandidates.Count == 0)
                {
                    Log.Info("[CleanOrphanConfigCode] 未发现可清理的孤儿配置代码(.cs)。");
                    if (showDialogs)
                    {
                        EditorUtility.DisplayDialog("清理孤儿配置代码", "未发现可清理的孤儿配置代码(.cs)。\n（白名单保护表已跳过）", "确定");
                    }
                    return ctx.Result;
                }

                if (showDialogs)
                {
                    const int maxPreview = 25;
                    var previewLines = allCandidates.Take(maxPreview).Select(Path.GetFileName).ToList();
                    if (allCandidates.Count > maxPreview)
                    {
                        previewLines.Add($"...等共 {allCandidates.Count} 个文件");
                    }
                    string message =
                        "注意：.cs 文件可能被业务代码或 #if 条件编译分支引用，清理前请确认无引用！\n" +
                        $"（白名单保护表已跳过：{string.Join(", ", ProtectedOrphanStems)}）\n\n" +
                        $"待清理文件（{allCandidates.Count} 个）：\n" +
                        string.Join("\n", previewLines);

                    if (!EditorUtility.DisplayDialog("确认清理孤儿配置代码(.cs)", message, "确认清理", "取消"))
                    {
                        Log.Info("[CleanOrphanConfigCode] 用户已取消清理。");
                        return ctx.Result;
                    }
                }

                SweepOrphanCodeAndRebuildRegistry(ctx, keepStems);
                ctx.Result.OrphanSweepExecuted = true;
                AssetDatabase.Refresh();
            }
            catch (Exception e)
            {
                ctx.Result.Error(e.ToString());
                Log.Error("[CleanOrphanConfigCode] 清理异常: {0}", e);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                ctx.Result.TableCount = ctx.DataDict.Count;
                ctx.Result.LogAllToConsole();
                if (showDialogs)
                {
                    var title = ctx.Result.HasErrors ? "清理孤儿配置代码失败" : "清理孤儿配置代码完成";
                    var errCount = ctx.Result.Issues.Count(i => i.Severity == IssueSeverity.Error);
                    var warnCount = ctx.Result.Issues.Count(i => i.Severity == IssueSeverity.Warning);
                    EditorUtility.DisplayDialog(
                        title,
                        $"有效表: {ctx.Result.TableCount}, 清理孤儿代码: {ctx.Result.SweptOrphanCodeCount}, {errCount} 错误, {warnCount} 警告",
                        "确定");
                }
            }
            return ctx.Result;
        }

        #endregion
        /// <summary>
        /// 严守反射契约：保持 4 参签名与重载数不变，供 Report 工具（ConfigRoundTripTest /
        /// SharedCacheSavingsReport / UncompressedClassSmokeTest）反射调用，恒不清扫孤儿。
        /// </summary>
        private static void LoadAllExcelData(ExcelExportContext ctx, bool buildScript = true, bool buildBytes = true, bool buildLanguage = true)
            => LoadAllExcelDataCore(ctx, buildScript, buildBytes, buildLanguage, sweepBytesOrphans: false, sweepCodeOrphans: false);

        /// <summary>
        /// 三阶段全量导出内核：Write-All -> Gate J -> Sweep-All。
        /// 返回是否通过闸门 J（加载成功、表清单非空、全部 bytes 落盘、ctx.Result 无错误）。
        /// </summary>
        private static bool LoadAllExcelDataCore(ExcelExportContext ctx, bool buildScript, bool buildBytes, bool buildLanguage, bool sweepBytesOrphans, bool sweepCodeOrphans)
        {
            try
            {
                ClearExportState(ctx);
                bool loadOk = LoadExcelData(ctx);
                if (!loadOk || ctx.DataDict.Count == 0)
                {
                    if (loadOk && ctx.DataDict.Count == 0)
                    {
                        ctx.Result.Error("未解析出任何有效配置表（DataDict 为空），已熔断中止，未执行写入或清扫");
                    }
                    Log.Error("[ExcelExport] 加载失败或表清单为空，已熔断中止（不清扫、不写代码）。");
                    return false;
                }

                bool allBytesWritten = true;
                if (buildScript || buildBytes || buildLanguage)
                {
                    allBytesWritten = BuildExcelData(ctx, buildScript, buildBytes, buildLanguage);
                }

                bool gateJ = loadOk && ctx.DataDict.Count > 0 && allBytesWritten && !ctx.Result.HasErrors;
                if (sweepBytesOrphans || sweepCodeOrphans)
                {
                    if (!gateJ)
                    {
                        Log.Warning("[ExcelExport] 闸门 J 未通过（存在错误或未全部落盘），已跳过阶段 3 孤儿清扫。");
                        return false;
                    }

                    if (ctx.UseSharedCache)
                    {
                        if (sweepBytesOrphans)
                        {
                            var outputPath = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigOutPutPath);
                            ConfigBinaryWriter.SweepOrphanBytes(outputPath, ctx.DataDict.Keys, ctx.Result, ProtectedOrphanStems);
                        }
                        if (sweepCodeOrphans)
                        {
                            SweepOrphanCodeAndRebuildRegistry(ctx, ctx.DataDict.Keys);
                        }
                        ctx.Result.OrphanSweepExecuted = true;
                    }
                    else
                    {
                        Log.Info("[ExcelExport] UseSharedCache=false（报告隔离输出目录），按门禁跳过孤儿清扫。");
                    }

                    EditorUtility.DisplayProgressBar("导表进度", "正在刷新资源...", 0.95f);
                    AssetDatabase.Refresh();
                    return gateJ;
                }

                if (buildScript || buildBytes || buildLanguage)
                {
                    EditorUtility.DisplayProgressBar("导表进度", "正在刷新资源...", 0.95f);
                    AssetDatabase.Refresh();
                }
                return gateJ;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>
        /// 加载所有的Excel数据
        /// </summary>
        /// <exception cref="Exception"></exception>
        public static void GetExcelSheetName(ExcelExportContext ctx)
        {
            var inputPath = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigTablePath);
            var files = Directory.GetFiles(inputPath, "*.*", SearchOption.AllDirectories)
                .Where(s => (s.EndsWith(".xls") || s.EndsWith(".xlsx")) && !Path.GetFileName(s).StartsWith("~")).ToArray();
            if (files.Length == 0)
            {
                Log.Error($"在 {inputPath} 目录下没有找到任何的Excel文件！请检查目录或路径是否正确");
                return;
            }
            ctx.NameToFileMap.Clear();


            foreach (var filename in files)
            {
                var configFilename = Path.GetFileName(filename);
                ctx.NameToFileMap[configFilename] = filename;
            }
        }

        private static void CreateDirectory(string directory)
        {
            // If the directory doesn't exist, create it.
            if (Directory.Exists(directory) == false)
                Directory.CreateDirectory(directory);
        }

        public static bool LoadExcelData(ExcelExportContext ctx)
        {
            //检查导出目录是否存在
            if (string.IsNullOrEmpty(Settings.UpdateSetting.ConfigTablePath))
            {
                const string msg = "请先设置配置表导出目录[ConfigTablePath]。";
                ctx.Result.Error(msg);
                Log.Error(msg);
                if (ctx.ShowDialogs)
                    SettingsService.OpenProjectSettings("Project/TEngine/UpdateSettings");
                return false;
            }
            if (string.IsNullOrEmpty(Settings.UpdateSetting.ConfigOutPutPath))
            {
                const string msg = "请先设置配置表导出目录[ConfigOutPutPath]。";
                ctx.Result.Error(msg);
                Log.Error(msg);
                if (ctx.ShowDialogs)
                    SettingsService.OpenProjectSettings("Project/TEngine/UpdateSettings");
                return false;
            }
            if (string.IsNullOrEmpty(Settings.UpdateSetting.ConfigLanguagePath))
            {
                const string msg = "请先设置配置表导出目录[ConfigLanguagePath]。";
                ctx.Result.Error(msg);
                Log.Error(msg);
                if (ctx.ShowDialogs)
                    SettingsService.OpenProjectSettings("Project/TEngine/UpdateSettings");
                return false;
            }

            var inputPath = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigTablePath);
            var languageFile = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigLanguagePath, "Localization.xlsx");
            //检查导入导出目录是否存在。不存在就创建相关目录
            CreateDirectory(inputPath);
            CreateDirectory(Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigOutPutPath));
            CreateDirectory(Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigLanguagePath));

            var files = Directory.GetFiles(inputPath, "*.*", SearchOption.AllDirectories)
                .Where(s => (s.EndsWith(".xls") || s.EndsWith(".xlsx")) && !Path.GetFileName(s).StartsWith("~")).ToArray();

            if (files.Length == 0)
            {
                var msg = $"在 {inputPath} 目录下没有找到任何的Excel文件！请检查目录或路径是否正确";
                ctx.Result.Error(msg);
                Log.Error(msg);
                return false;
            }
            //如果多语言目录下不存在多语言表，则拷贝默认多语言表
            if (File.Exists(languageFile) == false)
            {
                //拷贝默认多语言表
                File.Copy(Path.Combine(Application.dataPath, "Editor/ExcelTool/Config/Localization.xlsx"), languageFile);
            }

            ClearExportState(ctx);

            //读取多语言表。构建多语言表数据
            LocalizationExporter.GetLanguageExcelData(ctx, languageFile);

            //遍历所有的表
            int fileIndex = 0;
            foreach (var item in files)
            {
                fileIndex++;
                ShowFileProgress(fileIndex, files.Length, Path.GetFileName(item));
                GetExcelData(ctx, item);
            }
            return true;
        }

        // 阶段 1 & 2：写代码（不删旧文件）+ 写 bytes（不清扫、不刷新）+ 写多语言
        private static bool BuildExcelData(ExcelExportContext ctx, bool buildScript = true, bool buildBytes = true, bool buildLanguage = true)
        {
            //1.生成c#代码（阶段 1：始终合并注册表，不删除旧文件）
            if (buildScript)
            {
                EditorUtility.DisplayProgressBar("导表进度", "正在生成代码...", 0.7f);
                GenerateCodeFiles(ctx, ctx.DataDict.Keys, isDelete: false);
            }

            //2.生成二进制数据文件（延迟清扫与 Refresh 到阶段 3 末尾）
            bool allBytesWritten = true;
            if (buildBytes)
            {
                EditorUtility.DisplayProgressBar("导表进度", "正在写入bytes...", 0.85f);
                allBytesWritten = ConfigBinaryWriter.Serialize(ctx, ctx.DataDict.Keys, sweepOrphans: false, refreshAssetDatabase: false, result: ctx.Result, protectedStems: ProtectedOrphanStems);
            }
            if (buildLanguage)
            {
                var languageFile = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigLanguagePath, "Localization.xlsx");
                LocalizationExporter.SaveLanguageExcelData(ctx, languageFile);
                LocalizationExporter.SerializeLanguage(ctx);
            }
            return allBytesWritten;
        }

        //读表数据
        internal static List<string> GetExcelData_Internal(ExcelExportContext ctx, string fileName, HashSet<string> sheetFilter = null)
        {
            var loadedClassNames = new List<string>();
            if (Path.GetFileName(fileName).StartsWith("~"))
            {
                return loadedClassNames;
            }
            try
            {
                foreach (var sheet in SheetData.LoadWorkbook(fileName))
                {
                    if (sheetFilter != null && !sheetFilter.Contains(sheet.SheetName))
                        continue;
                    var result = ParseWorksheet(ctx, sheet, fileName);
                    if (result != null) loadedClassNames.AddRange(result);
                }
            }
            catch (Exception e)
            {
                Log.Error($"错误信息： {e}");
                if (ctx.ShowDialogs)
                {
                    EditorUtility.DisplayDialog("注意！！！", $"\n表：{fileName}\n 错误信息:{e}！", "确定");
                }
                throw new ValidationException($"请关闭 {fileName} 后再导表！");
            }

            return loadedClassNames;
        }

        public static List<string> GetExcelData(ExcelExportContext ctx, string fileName)
            => GetExcelData_Internal(ctx, fileName);

        /// <summary>
        /// 导出单个 sheet
        /// </summary>
        public static void GenerateSingleSheet(ExcelExportContext ctx, string fileName, string sheetName, bool isDelete = false)
        {
            try
            {
                var inputPath = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigTablePath);
                var languageFile = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigLanguagePath, "Localization.xlsx");
                CreateDirectory(inputPath);
                CreateDirectory(Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigOutPutPath));
                CreateDirectory(Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigLanguagePath));
                if (!File.Exists(languageFile))
                    File.Copy(Path.Combine(Application.dataPath, "Editor/ExcelTool/Config/Localization.xlsx"), languageFile);

                ClearExportState(ctx);
                LocalizationExporter.GetLanguageExcelData(ctx, languageFile);

                if (ctx.NameToFileMap.Count == 0)
                    GetExcelSheetName(ctx);

                var sheetFilter = new HashSet<string> { sheetName };
                List<string> loadedClassNames = new List<string>();

                if (ctx.NameToFileMap.TryGetValue(fileName, out var filePath))
                {
                    loadedClassNames = GetExcelData_Internal(ctx, filePath, sheetFilter);
                }
                else
                {
                    Debug.LogWarning($"[GenerateSingleSheet] 未找到文件映射: '{fileName}'");
                }

                if (loadedClassNames.Count > 0)
                {
                    EditorUtility.DisplayProgressBar("导表进度", "正在生成代码...", 0.7f);
                    GenerateCodeFiles(ctx, loadedClassNames, isDelete);

                    EditorUtility.DisplayProgressBar("导表进度", "正在写入bytes...", 0.85f);
                    ConfigBinaryWriter.Serialize(ctx, loadedClassNames, sweepOrphans: false, refreshAssetDatabase: true, result: ctx.Result);
                }

                EditorUtility.DisplayProgressBar("导表进度", "正在刷新资源...", 0.95f);
                LocalizationExporter.SaveLanguageExcelData(ctx, languageFile);
                LocalizationExporter.SerializeLanguage(ctx);

                ctx.Result.TableCount = loadedClassNames.Count;
                ctx.Result.GeneratedFileCount = ctx.DataDict.Count;
                Log.Info("[GenerateSingleSheet] 非全量导出，未做孤儿清扫");
                ctx.Result.LogAllToConsole();
                if (ctx.ShowDialogs)
                {
                    ctx.Result.ShowDialog();
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>
        /// 解析单个 worksheet，返回成功解析的 className 列表（跳过的 sheet 返回 null）
        /// </summary>
        private static List<string> ParseWorksheet(ExcelExportContext ctx,
            SheetData sheet, string fileName)
        {
            var className = sheet.SheetName;
            // 检查 className 第一个字符是否为 # 号。如果是则跳过
            if (className.StartsWith("#"))
            {
                return null;
            }
            ctx.Validator.ValidateCSharpIdentifier(className, "sheet className", fileName, sheet.SheetName);

            var startTag = sheet.GetCell(1, 1);
            if (string.IsNullOrEmpty(startTag) || !startTag.StartsWith("##"))
            {
                return null;
            }
            if (sheet.RowCount == 0)
            {
                return null;
            }
            //可以是同名的表，但是表不导出。不导出后才检查是否同名
            if (ctx.DataDict.ContainsKey(className))
            {
                throw new ValidationException($"Duplicate config sheet/className '{className}'. File: {fileName}, Sheet: {sheet.SheetName} old filename :{ctx.ClassDictInfo[className]}");
            }
            if (ctx.ClassIndexType.ContainsKey(className))
            {
                throw new ValidationException($"Duplicate config sheet/className '{className}' in classIndexType. File: {fileName}, Sheet: {sheet.SheetName} old filename :{ctx.ClassDictInfo[className]}");
            }
            var dataList = new List<ConfigData[]>();
            // 使用 SheetHeaderReader 解析表头
            var header = SheetHeaderReader.Read(sheet, fileName, className);

            var typeMap = header.TypeMap;
            var nameMap = header.NameMap;
            var ignoreRows = header.IgnoreRows;
            int keyIndex = header.KeyIndex;
            int dataStartRow = header.DataStartRow;

            // D25: KeyIndex=0 检查 — 无法确定主键列时提前报错
            if (keyIndex == 0 || !typeMap.ContainsKey(keyIndex))
                throw new ValidationException($"无法确定表 '{className}' 的主键列，请检查 ##lb-labels## 行");

            // 没有数据行（所有行都是表头标记），跳过该 sheet
            if (dataStartRow < 1)
                return null;

            // 验证类型
            var invalidTypes = new List<int>();
            foreach (var kvp in typeMap)
            {
                if (!SchemaValidator.IsKnownType(kvp.Value))
                {
                    Log.Warning($"未知数据类型 '{kvp.Value}'，已忽略该列。文件:{fileName} 表:{className} 列:{kvp.Key}");
                    invalidTypes.Add(kvp.Key);
                }
            }
            foreach (var col in invalidTypes)
            {
                typeMap.Remove(col);
                ignoreRows[col] = true;
            }

            // 验证字段名
            var fieldNames = new HashSet<string>();
            foreach (var kvp in nameMap)
            {
                ctx.Validator.EnsureUniqueFieldName(fieldNames, kvp.Value, fileName, sheet.SheetName, kvp.Key);
                ctx.Validator.ValidateCSharpIdentifier(kvp.Value, "field name", fileName, sheet.SheetName, -1, kvp.Key);
            }

            int rowCount = sheet.RowCount;
            int colCount = sheet.ColCount;

            for (int row = dataStartRow; row <= rowCount; row++)
            {
                // ##lb-row## 在数据区也跳过该行
                var firstValue = sheet.GetCell(row, 1);
                if (firstValue == Label_Row)
                    continue;

                var configDataList = new List<ConfigData>();
                bool isBreakRow = false;

                for (var col = 1; col <= colCount; col++)
                {
                    // 如果是忽略的数据，则跳过
                    if (ignoreRows.ContainsKey(col))
                    {
                        continue;
                    }

                    var data = new ConfigData
                    {
                        Type = typeMap[col],
                        Data = sheet.GetCell(row, col),
                        Name = nameMap[col]
                    };
                    //如果此行数据是key，并且数据为空的时候直接跳出循环
                    if (col == keyIndex && string.IsNullOrEmpty(data.Data))
                    {
                        isBreakRow = true;
                        break;
                    }
                    if (data.Type.ToLower() == Label_Language)
                    {
                        if (ctx.LocalizationService.TryGetLanguageId(data.Data, out var index))
                        {
                            data.Data = index.ToString();
                        }
                        else
                        {
                            var newId = ctx.LocalizationService.GetOrCreateLanguageId(data.Data);
                            data.Data = newId.ToString();
                        }
                    }
                    //这里处理多语言
                    configDataList.Add(data);
                }

                if (!isBreakRow)
                    dataList.Add(configDataList.ToArray());
                else
                    break;
            }

            if (string.IsNullOrEmpty(className))
            {
                throw new ValidationException($"空的类名（excel 页签名）, 路径:  {fileName}");
            }
            // 添加sheet到文件的映射
            ctx.ClassIndexType.Add(className, typeMap[keyIndex]);
            ctx.DataDict.Add(className, dataList);
            ctx.ClassDictInfo.Add(className, fileName);
            // 解析组合辅助索引（##lb-labels## 的 ~ 前缀声明）
            if (header.CompoundIndexLabels.Count > 0)
            {
                ctx.CompoundIndexes[className] = BuildCompoundIndexes(header.CompoundIndexLabels, nameMap, typeMap, className, fileName);
            }
            // 分析重复数据，构建共享缓存
            if (ctx.UseSharedCache)
            {
                var analyzer = new SharedCacheAnalyzer();
                ctx.SharedCacheInfos[className] = analyzer.Analyze(className, dataList, nameMap, typeMap);
            }

            return new List<string> { className };
        }

        /// <summary>
        /// 将组合索引成员列集合转为单个 CompoundIndex：所有 ##lb-labels## 的 ~ 标记列
        /// 合并为一个联合索引，组名用表名（英文）。字段名从 ##lb-names## 读，成员按列号顺序＝构造函数读取顺序。
        /// </summary>
        private static List<CompoundIndex> BuildCompoundIndexes(
            HashSet<int> memberCols,
            Dictionary<int, string> nameMap,
            Dictionary<int, string> typeMap,
            string className,
            string fileName)
        {
            var idx = new CompoundIndex { GroupName = className };
            foreach (var col in memberCols.OrderBy(c => c))
            {
                if (!nameMap.TryGetValue(col, out var fieldName))
                    throw new ValidationException($"表 '{className}' 的组合索引列 {col} 无对应字段名。文件:{fileName}");
                if (!typeMap.TryGetValue(col, out var fieldType))
                    throw new ValidationException($"表 '{className}' 的组合索引列 {col}（字段 {fieldName}）无对应类型。文件:{fileName}");

                idx.Members.Add(new CompoundIndexMember { Name = fieldName, Type = fieldType });
            }
            return new List<CompoundIndex> { idx };
        }


        /// <summary>
        /// 阶段 3b（仅 Gate J 通过后执行）：
        /// ① 先以 rebuildAll=true 原子覆写 ConfigTableRegistry.cs（保留白名单 ProtectedOrphanStems 中且类文件仍存在的条目）；
        /// ② 再清扫 GameConfig/ (*Config.cs / *Item.cs) 与 Report/Generated/ (*Uncompressed.cs) 中不在清单且不在白名单内的自动生成孤儿类。
        /// 先缩注册表再删类，避免中途中断导致 CS0246 编译错。
        /// </summary>
        private static void SweepOrphanCodeAndRebuildRegistry(ExcelExportContext ctx, IEnumerable<string> activeClassNames)
        {
            var keepStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (activeClassNames != null)
            {
                foreach (var className in activeClassNames)
                {
                    if (!string.IsNullOrEmpty(className))
                    {
                        keepStems.Add(className);
                    }
                }
            }

            if (keepStems.Count == 0)
            {
                ctx.Result.Error("SweepOrphanCodeAndRebuildRegistry 拒绝空表清单，已中止代码清扫与注册表重建。");
                return;
            }

            var scriptFolder = Path.Combine(Application.dataPath, ExcelExportContext.ScriptFolder);
            string registryCode = ConfigTableRegistryGenerator.Build(scriptFolder, keepStems, rebuildAll: true, protectedStems: ProtectedOrphanStems);
            string registryFinalPath = ConfigTableRegistryGenerator.GetRegistryPath(scriptFolder);
            string registryTempPath = registryFinalPath + ".tmp";
            try
            {
                File.WriteAllText(registryTempPath, registryCode);
                AtomicReplaceFile(registryTempPath, registryFinalPath);
            }
            finally
            {
                if (File.Exists(registryTempPath))
                {
                    File.Delete(registryTempPath);
                }
            }

            SweepOrphanCodeFiles(scriptFolder, keepStems, new[] { "Config.cs", "Item.cs" }, ctx.Result);
            SweepOrphanCodeFiles(Path.Combine(Application.dataPath, UncompressedScriptFolder), keepStems, new[] { "Uncompressed.cs" }, ctx.Result);
        }

        private static List<string> CollectOrphanCodeCandidates(string directory, HashSet<string> keepStems, string[] managedSuffixes)
        {
            var candidates = new List<string>();
            if (!Directory.Exists(directory))
            {
                return candidates;
            }

            foreach (var file in Directory.GetFiles(directory, "*.cs", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(file);
                string matchedSuffix = null;
                foreach (var suffix in managedSuffixes)
                {
                    if (fileName.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        matchedSuffix = suffix;
                        break;
                    }
                }
                if (matchedSuffix == null)
                {
                    continue;
                }

                var stem = fileName.Substring(0, fileName.Length - matchedSuffix.Length);
                if (keepStems.Contains(stem) || ProtectedOrphanStems.Contains(stem))
                {
                    continue;
                }

                // 统一用 GeneratedCodeMarker（"<auto-generated by ExcelTool>"）识别自动生成文件，不误删手写文件。
                var content = File.ReadAllText(file);
                if (!content.Contains(ScriptGenerator.GeneratedCodeMarker))
                {
                    continue;
                }

                candidates.Add(file);
            }
            return candidates;
        }

        private static void SweepOrphanCodeFiles(string directory, HashSet<string> keepStems, string[] managedSuffixes, ExcelExportResult result)
        {
            var candidates = CollectOrphanCodeCandidates(directory, keepStems, managedSuffixes);
            foreach (var file in candidates)
            {
                var fileName = Path.GetFileName(file);
                try
                {
                    File.Delete(file);
                    result.SweptOrphanCodeCount++;
                    result.SweptOrphanFiles.Add(fileName);
                    result.Warning($"已清扫孤儿代码: {fileName}", filePath: file);
                }
                catch (Exception e)
                {
                    result.Warning($"清扫孤儿代码失败: {fileName} ({e.Message})", filePath: file);
                }
            }
        }

        // 生成代码文件（阶段 1：只写新/更新文件与合并版注册表，不再在写前删旧文件；孤儿清扫与注册表收缩由阶段 3b 负责）
        public static void GenerateCodeFiles(ExcelExportContext ctx, IEnumerable<string> selectedSheets, bool isDelete)
        {
            var templatePath = Path.Combine(Application.dataPath, "Editor/ExcelTool/TableBase.txt");
            var templateContent = File.ReadAllText(templatePath);

            var tempFiles = new List<(string tempPath, string finalPath)>();
            try
            {
                // 第一遍：全部写入 .tmp 临时文件
                foreach (var className in selectedSheets)
                {
                    if (ctx.DataDict.TryGetValue(className, out var dataList))
                    {
                        ctx.SharedCacheInfos.TryGetValue(className, out var sharedCacheInfos);
                        ctx.CompoundIndexes.TryGetValue(className, out var compoundIndexes);
                        var scriptFolder = Path.Combine(Application.dataPath, ExcelExportContext.ScriptFolder);
                        var scriptGenerator = new ScriptGenerator(scriptFolder, className, dataList, sharedCacheInfos, ctx.ClassIndexType[className], compoundIndexes);
                        var code = scriptGenerator.CreateCodeV2(templateContent);
                        string finalPath = Path.Combine(scriptFolder, $"{className}Item.cs");
                        string tempPath = finalPath + ".tmp";
                        File.WriteAllText(tempPath, code);
                        tempFiles.Add((tempPath, finalPath));

                        // 无缓存版类写到 Editor-only 目录（不入运行时 GameProto 程序集）。
                        // GetUncompressedClasses 返回裸类文本，这里手动包 namespace TEngine { ... }，
                        // 与压缩版 *Item.cs 的命名空间保持一致（GameProto 与 Report asmdef 都在 TEngine 命名空间下用这些类型）。
                        string uncompressedCode = scriptGenerator.GetUncompressedClasses();
                        if (!string.IsNullOrWhiteSpace(uncompressedCode))
                        {
                            string uncFolder = Path.Combine(Application.dataPath, UncompressedScriptFolder);
                            Directory.CreateDirectory(uncFolder);
                            string uncFinalPath = Path.Combine(uncFolder, $"{className}Uncompressed.cs");
                            string uncTempPath = uncFinalPath + ".tmp";
                            string uncFileContent = "// <auto-generated by ExcelTool - Editor-only, 不入运行时>\n" +
                                                    "/*无共享缓存版本类，供报告工具加载 useSharedCache=false 导出的 bytes*/\n" +
                                                    "using System;\n" +
                                                    "using System.Collections.Generic;\n" +
                                                    "using UnityEngine.Scripting;\n" +
                                                    "using UnityEngine;\n" +
                                                    "using Luban;\n" +
                                                    "namespace TEngine\n{\n" +
                                                    uncompressedCode +
                                                    "\n}\n";
                            File.WriteAllText(uncTempPath, uncFileContent);
                            tempFiles.Add((uncTempPath, uncFinalPath));
                        }
                    }
                }

                // 注册表与表类同批生成：阶段 1 始终合并既有条目（rebuildAll: false），temp+AtomicReplaceFile 原子落盘
                var registryScriptFolder = Path.Combine(Application.dataPath, ExcelExportContext.ScriptFolder);
                string registryCode = ConfigTableRegistryGenerator.Build(registryScriptFolder, selectedSheets, rebuildAll: false);
                string registryFinalPath = ConfigTableRegistryGenerator.GetRegistryPath(registryScriptFolder);
                string registryTempPath = registryFinalPath + ".tmp";
                File.WriteAllText(registryTempPath, registryCode);
                tempFiles.Add((registryTempPath, registryFinalPath));

                // 第二遍：全部成功后原子替换目标文件
                foreach (var (tempPath, finalPath) in tempFiles)
                {
                    AtomicReplaceFile(tempPath, finalPath);
                }
            }
            finally
            {
                // 清理残留的 .tmp 文件
                foreach (var (tempPath, _) in tempFiles)
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
            }
        }

        // 新增：生成选中项的公共方法
        public static void GenerateSelectedSheets(ExcelExportContext ctx, IEnumerable<string> selectedSheets, bool isDelete)
        {
            GenerateSelectedSheetsCore(ctx, selectedSheets, isDelete, showDialog: true);
        }

        /// <summary>
        /// AI/自动化专用：按文件名导出（结果弹窗不弹，进度条保留），自建导出上下文，返回结果对象可编程读取
        /// （Success/TableCount/GeneratedFileCount/Issues）。fileNames 为表仓内文件名（如 "Goods.xlsx"，
        /// 该文件的全部 sheet 一次导出）。MCP execute_code 可直接调用。
        /// </summary>
        public static ExcelExportResult ExportSheetsSilent(IEnumerable<string> fileNames, bool useSharedCache = true)
        {
            var ctx = CreateExportContext(useSharedCache);
            ctx.ShowDialogs = false;
            return GenerateSelectedSheetsCore(ctx, fileNames, isDelete: false, showDialog: false);
        }

        /// <summary>按文件导出实现内核。showDialog=false 时不弹结果窗（AI/自动化调用用，结果经返回值读取）。</summary>
        private static ExcelExportResult GenerateSelectedSheetsCore(ExcelExportContext ctx, IEnumerable<string> selectedSheets, bool isDelete, bool showDialog)
        {
            try
            {
                // 初始化目录和语言表（与 LoadExcelData 对齐，但不扫描全部文件）
                var inputPath = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigTablePath);
                var languageFile = Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigLanguagePath, "Localization.xlsx");
                CreateDirectory(inputPath);
                CreateDirectory(Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigOutPutPath));
                CreateDirectory(Path.Combine(Application.dataPath, Settings.UpdateSetting.ConfigLanguagePath));
                if (!File.Exists(languageFile))
                    File.Copy(Path.Combine(Application.dataPath, "Editor/ExcelTool/Config/Localization.xlsx"), languageFile);

                ClearExportState(ctx);

                var enumerable = selectedSheets as string[] ?? selectedSheets.ToArray();
                var selectedClassNames = new List<string>();
                LocalizationExporter.GetLanguageExcelData(ctx, languageFile);

                // 确保 NameToFileMap 已填充 — ctx 可能是新建的，需要扫描文件
                if (ctx.NameToFileMap.Count == 0)
                    GetExcelSheetName(ctx);

                int fileIndex = 0;
                foreach (var item in enumerable)
                {
                    fileIndex++;
                    ShowFileProgress(fileIndex, enumerable.Length, item);
                    if (ctx.NameToFileMap.TryGetValue(item, out var filePath))
                    {
                        selectedClassNames.AddRange(GetExcelData(ctx, filePath));
                    }
                    else
                    {
                        Debug.LogWarning($"[GenerateSelectedSheets] 未找到文件映射: '{item}'。NameToFileMap 中有 {ctx.NameToFileMap.Count} 个条目: {string.Join(", ", ctx.NameToFileMap.Keys.Take(5))}...");
                    }
                }

                EditorUtility.DisplayProgressBar("导表进度", "正在生成代码...", 0.7f);
                GenerateCodeFiles(ctx, selectedClassNames, isDelete);

                EditorUtility.DisplayProgressBar("导表进度", "正在写入bytes...", 0.85f);
                ConfigBinaryWriter.Serialize(ctx, selectedClassNames, sweepOrphans: false, refreshAssetDatabase: true, result: ctx.Result);

                EditorUtility.DisplayProgressBar("导表进度", "正在刷新资源...", 0.95f);
                LocalizationExporter.SaveLanguageExcelData(ctx, languageFile);
                LocalizationExporter.SerializeLanguage(ctx);

                ctx.Result.TableCount = selectedClassNames.Count;
                ctx.Result.GeneratedFileCount = ctx.DataDict.Count;
                Debug.Log($"[GenerateSelectedSheets] 选中 {enumerable.Length} 个文件, 解析到 {selectedClassNames.Count} 个类名, DataDict 中有 {ctx.DataDict.Count} 个表");
                Log.Info("[GenerateSelectedSheets] 非全量导出，未做孤儿清扫");
                ctx.Result.LogAllToConsole();
                if (showDialog && ctx.ShowDialogs)
                    ctx.Result.ShowDialog();
            }
            catch (Exception e)
            {
                ctx.Result.Error(e.ToString());
                ctx.Result.LogAllToConsole();
                if (showDialog && ctx.ShowDialogs)
                    ctx.Result.ShowDialog();
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            return ctx.Result;
        }
    }
}
