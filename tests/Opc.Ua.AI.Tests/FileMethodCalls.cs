// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Calls the typed FileType method handlers the AI stream files bind. The stream
    /// file handlers complete synchronously, so the helpers keep the tests synchronous.
    /// </summary>
    internal static class FileMethodCalls
    {
        public static ServiceResult Invoke(
            OpenMethodState method,
            ISystemContext context,
            MethodState? _,
            NodeId objectId,
            byte mode,
            ref uint fileHandle)
        {
            OpenMethodStateResult result = Completed(
                method.OnCall!(new NodeCallbackContext(context), method, objectId, mode));
            fileHandle = result.FileHandle;
            return result.ServiceResult ?? ServiceResult.Good;
        }

        public static ServiceResult Invoke(
            CloseMethodState method,
            ISystemContext context,
            MethodState? _,
            NodeId objectId,
            uint fileHandle)
        {
            return Completed(
                method.OnCall!(new NodeCallbackContext(context), method, objectId, fileHandle))
                .ServiceResult ??
                ServiceResult.Good;
        }

        public static ServiceResult Invoke(
            ReadMethodState method,
            ISystemContext context,
            MethodState? _,
            NodeId objectId,
            uint fileHandle,
            int length,
            ref ByteString data)
        {
            ReadMethodStateResult result = Completed(
                method.OnCall!(new NodeCallbackContext(context), method, objectId, fileHandle, length));
            data = result.Data;
            return result.ServiceResult ?? ServiceResult.Good;
        }

        public static ServiceResult Invoke(
            WriteMethodState method,
            ISystemContext context,
            MethodState? _,
            NodeId objectId,
            uint fileHandle,
            ByteString data)
        {
            return Completed(
                method.OnCall!(new NodeCallbackContext(context), method, objectId, fileHandle, data))
                .ServiceResult ??
                ServiceResult.Good;
        }

        public static ServiceResult Invoke(
            GetPositionMethodState method,
            ISystemContext context,
            MethodState? _,
            NodeId objectId,
            uint fileHandle,
            ref ulong position)
        {
            GetPositionMethodStateResult result = Completed(
                method.OnCall!(new NodeCallbackContext(context), method, objectId, fileHandle));
            position = result.Position;
            return result.ServiceResult ?? ServiceResult.Good;
        }

        public static ServiceResult Invoke(
            SetPositionMethodState method,
            ISystemContext context,
            MethodState? _,
            NodeId objectId,
            uint fileHandle,
            ulong position)
        {
            return Completed(
                method.OnCall!(new NodeCallbackContext(context), method, objectId, fileHandle, position))
                .ServiceResult ??
                ServiceResult.Good;
        }

        private static T Completed<T>(ValueTask<T> pending)
        {
            Assert.That(pending.IsCompleted, Is.True, "The stream file handlers complete synchronously.");
            return pending.Result;
        }
    }
}
