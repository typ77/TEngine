using System.Collections.Generic;
using System.Linq;
using UnityEditor;

namespace TEngine.Editor.ExcelTool
{
    public class ExcelExportResult
    {
        public List<ExcelExportIssue> Issues { get; } = new List<ExcelExportIssue>();
        public bool HasErrors => Issues.Any(i => i.Severity == IssueSeverity.Error);
        public bool Success => !HasErrors;
        public int TableCount { get; set; }
        public int GeneratedFileCount { get; set; }
        public bool OrphanSweepExecuted { get; set; }
        public int SweptOrphanBytesCount { get; set; }
        public int SweptOrphanCodeCount { get; set; }
        public List<string> SweptOrphanFiles { get; } = new List<string>();

        public void Reset()
        {
            Issues.Clear();
            TableCount = 0;
            GeneratedFileCount = 0;
            OrphanSweepExecuted = false;
            SweptOrphanBytesCount = 0;
            SweptOrphanCodeCount = 0;
            SweptOrphanFiles.Clear();
        }

        public void Error(string message, string filePath = null, string sheetName = null,
                           int row = -1, int col = -1, string fieldName = null)
        {
            Issues.Add(new ExcelExportIssue
            {
                Severity = IssueSeverity.Error,
                Message = message,
                FilePath = filePath,
                SheetName = sheetName,
                Row = row,
                Column = col,
                FieldName = fieldName
            });
        }

        public void Warning(string message, string filePath = null, string sheetName = null,
                             int row = -1, int col = -1, string fieldName = null)
        {
            Issues.Add(new ExcelExportIssue
            {
                Severity = IssueSeverity.Warning,
                Message = message,
                FilePath = filePath,
                SheetName = sheetName,
                Row = row,
                Column = col,
                FieldName = fieldName
            });
        }

        public string GetSummary()
        {
            var errorCount = Issues.Count(i => i.Severity == IssueSeverity.Error);
            var warningCount = Issues.Count(i => i.Severity == IssueSeverity.Warning);
            if (OrphanSweepExecuted)
            {
                if (SweptOrphanCodeCount > 0)
                {
                    return $"导出完成: {TableCount} 表, {GeneratedFileCount} 文件, 清扫孤儿 bytes {SweptOrphanBytesCount} / 代码 {SweptOrphanCodeCount}, {errorCount} 错误, {warningCount} 警告";
                }
                return $"导出完成: {TableCount} 表, {GeneratedFileCount} 文件, 清扫孤儿 bytes {SweptOrphanBytesCount}（.cs 不自动清理）, {errorCount} 错误, {warningCount} 警告";
            }
            if (HasErrors)
            {
                return $"导出失败: {TableCount} 表, {GeneratedFileCount} 文件, 未做孤儿清扫, {errorCount} 错误, {warningCount} 警告";
            }
            return $"导出完成: {TableCount} 表, {GeneratedFileCount} 文件, 非全量导出，未做孤儿清扫, {errorCount} 错误, {warningCount} 警告";
        }

        public void LogAllToConsole()
        {
            foreach (var issue in Issues)
            {
                if (issue.Severity == IssueSeverity.Error)
                    UnityEngine.Debug.LogError(issue.ToString());
                else
                    UnityEngine.Debug.LogWarning(issue.ToString());
            }
        }

        public void ShowDialog()
        {
            if (HasErrors)
                EditorUtility.DisplayDialog("导表失败", GetSummary() + "\n\n详情请查看 Console", "确定");
            else
                EditorUtility.DisplayDialog("导表完成", GetSummary(), "确定");
        }
    }
}
