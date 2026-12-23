// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Moq;
using Opc.Ua.Server;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Builds the call context and retained-result fixtures for direct method callbacks.
    /// </summary>
    internal static class TestCallContext
    {
        /// <summary>
        /// Creates a call context over a mocked system context.
        /// </summary>
        public static NodeCallbackContext Create()
        {
            return new NodeCallbackContext(Mock.Of<ISystemContext>());
        }

        /// <summary>
        /// Creates an address-space fixture containing the supplied results on one pipeline.
        /// </summary>
        public static IAddressSpaceEditor CreateRetainedResults(
            InferencePipelineState pipeline, params string[] resultIds)
        {
            var folder = new FolderState(pipeline);
            pipeline.Results = folder;
            var addressSpace = new Mock<IAddressSpaceEditor>();
            foreach (string resultId in resultIds)
            {
                var nodeId = new NodeId(resultId, 4);
                var result = new InspectionResultState(folder)
                {
                    NodeId = nodeId,
                    ResultId = PropertyState<string>.With<VariantBuilder>(null!, resultId)
                };
                folder.AddChild(result);
                addressSpace.Setup(editor => editor.Find(nodeId)).Returns(result);
            }
            return addressSpace.Object;
        }
    }
}
