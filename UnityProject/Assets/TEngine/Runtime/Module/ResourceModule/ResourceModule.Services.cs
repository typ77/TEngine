using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using YooAsset;

namespace TEngine
{
    /// <summary>
    /// 远端资源地址查询服务类
    /// </summary>
    internal class RemoteServices : IRemoteService
    {
        private readonly string _defaultHostServer;
        private readonly string _fallbackHostServer;

        public RemoteServices(string defaultHostServer, string fallbackHostServer)
        {
            _defaultHostServer = defaultHostServer;
            _fallbackHostServer = fallbackHostServer;
        }

        IReadOnlyList<string> IRemoteService.GetRemoteUrls(string fileName)
        {
            return new List<string>
            {
                $"{_defaultHostServer}/{fileName}",
                $"{_fallbackHostServer}/{fileName}"
            };
        }
    }

    /// <summary>
    /// 文件流加密方式
    /// </summary>
    public class FileStreamEncryption : IBundleEncryptor
    {
        public BundleEncryptResult Encrypt(BundleEncryptArgs args)
        {
            var fileData = File.ReadAllBytes(args.FilePath);
            for (int i = 0; i < fileData.Length; i++)
            {
                fileData[i] ^= BundleStream.KEY;
            }

            return new BundleEncryptResult(true, fileData);
        }
    }

    /// <summary>
    /// 资源文件流加载解密类
    /// </summary>
    /// <remarks>基于解密流的流式加载，适用于大文件场景。</remarks>
    public class FileStreamDecryption : IBundleStreamDecryptor
    {
        /// <summary>
        /// 获取流式读取时使用的缓冲区大小
        /// </summary>
        int IBundleStreamDecryptor.GetBufferSize(BundleDecryptArgs args)
        {
            return GetManagedReadBufferSize();
        }

        /// <summary>
        /// 创建用于解密读取的流实例
        /// 注意：加载流对象在资源包对象释放的时候会自动释放
        /// </summary>
        Stream IBundleStreamDecryptor.CreateDecryptionStream(BundleDecryptArgs args)
        {
            return new BundleStream(args.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        private static int GetManagedReadBufferSize()
        {
            return 1024;
        }
    }

    /// <summary>
    /// 文件偏移加密方式
    /// </summary>
    public class FileOffsetEncryption : IBundleEncryptor
    {
        public BundleEncryptResult Encrypt(BundleEncryptArgs args)
        {
            int offset = 32;
            byte[] fileData = File.ReadAllBytes(args.FilePath);
            var encryptedData = new byte[fileData.Length + offset];
            Buffer.BlockCopy(fileData, 0, encryptedData, offset, fileData.Length);

            return new BundleEncryptResult(true, encryptedData);
        }
    }

    /// <summary>
    /// 资源文件偏移加载解密类
    /// </summary>
    /// <remarks>基于偏移量的直接加载，无内存拷贝开销。</remarks>
    public class FileOffsetDecryption : IBundleOffsetDecryptor
    {
        /// <summary>
        /// 获取解密数据的起始偏移量（字节）
        /// </summary>
        long IBundleOffsetDecryptor.GetFileOffset(BundleDecryptArgs args)
        {
            return GetFileOffset();
        }

        private static long GetFileOffset()
        {
            return 32;
        }
    }


    #region WebDecryptionServices
    /// <summary>
    /// 资源文件偏移加载解密类（Web平台内存解密）
    /// </summary>
    public class FileOffsetWebDecryption : IBundleMemoryDecryptor
    {
        public byte[] GetDecryptedData(BundleDecryptArgs args)
        {
            int offset = GetFileOffset();
            byte[] decryptedData = new byte[args.FileData.Length - offset];
            Buffer.BlockCopy(args.FileData, offset, decryptedData, 0, decryptedData.Length);
            return decryptedData;
        }

        private static int GetFileOffset()
        {
            return 32;
        }
    }

    public class FileStreamWebDecryption : IBundleMemoryDecryptor
    {
        public byte[] GetDecryptedData(BundleDecryptArgs args)
        {
            // 优化：使用Buffer批量操作替代逐字节异或
            byte[] decryptedData = new byte[args.FileData.Length];
            Buffer.BlockCopy(args.FileData, 0, decryptedData, 0, args.FileData.Length);

            for (int i = 0; i < decryptedData.Length; i++)
            {
                decryptedData[i] ^= BundleStream.KEY;
            }

            return decryptedData;
        }
    }
    #endregion
}

/// <summary>
/// 资源文件解密流
/// </summary>
public class BundleStream : FileStream
{
    public const byte KEY = 64;

    public BundleStream(string path, FileMode mode, FileAccess access, FileShare share) : base(path, mode, access,
        share)
    {
    }

    public BundleStream(string path, FileMode mode) : base(path, mode)
    {
    }

    public override int Read(byte[] array, int offset, int count)
    {
        var index = base.Read(array, offset, count);
        for (int i = 0; i < array.Length; i++)
        {
            array[i] ^= KEY;
        }
        return index;
    }
}