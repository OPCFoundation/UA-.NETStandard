// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;

namespace TestData
{
    public partial class MethodTestState
    {
        /// <summary>
        /// Initializes the object as a collection of counters which change value on read.
        /// </summary>
        protected override void OnAfterCreate(ISystemContext context, NodeState node, CancellationToken ct = default)
        {
            base.OnAfterCreate(context, node, ct);

            ScalarMethod1!.OnCall = OnScalarValue1;
            ScalarMethod2!.OnCall = OnScalarValue2;
            ScalarMethod3!.OnCall = OnScalarValue3;
            ArrayMethod1!.OnCall = OnArrayValue1;
            ArrayMethod2!.OnCall = OnArrayValue2;
            ArrayMethod3!.OnCall = OnArrayValue3;
            UserScalarMethod1!.OnCall = OnUserScalarValue1;
            UserScalarMethod2!.OnCall = OnUserScalarValue2;
            UserArrayMethod1!.OnCall = OnUserArrayValue1;
            UserArrayMethod2!.OnCall = OnUserArrayValue2;
        }

        private ValueTask<ScalarValue1MethodStateResult> OnScalarValue1(
            NodeCallbackContext callContext,
            ScalarValue1MethodState method,
            NodeId objectId,
            bool booleanIn,
            sbyte sByteIn,
            byte byteIn,
            short int16In,
            ushort uInt16In,
            int int32In,
            uint uInt32In,
            long int64In,
            ulong uInt64In,
            float floatIn,
            double doubleIn)
        {
            bool booleanOut = default!;
            sbyte sByteOut = default!;
            byte byteOut = default!;
            short int16Out = default!;
            ushort uInt16Out = default!;
            int int32Out = default!;
            uint uInt32Out = default!;
            long int64Out = default!;
            ulong uInt64Out = default!;
            float floatOut = default!;
            double doubleOut = default!;
            ServiceResult result = OnScalarValue1Core(
                callContext.SystemContext,
                method,
                objectId,
                booleanIn,
                sByteIn,
                byteIn,
                int16In,
                uInt16In,
                int32In,
                uInt32In,
                int64In,
                uInt64In,
                floatIn,
                doubleIn,
                ref booleanOut,
                ref sByteOut,
                ref byteOut,
                ref int16Out,
                ref uInt16Out,
                ref int32Out,
                ref uInt32Out,
                ref int64Out,
                ref uInt64Out,
                ref floatOut,
                ref doubleOut);
            return new ValueTask<ScalarValue1MethodStateResult>(new ScalarValue1MethodStateResult
            {
                ServiceResult = result,
                BooleanOut = booleanOut,
                SByteOut = sByteOut,
                ByteOut = byteOut,
                Int16Out = int16Out,
                UInt16Out = uInt16Out,
                Int32Out = int32Out,
                UInt32Out = uInt32Out,
                Int64Out = int64Out,
                UInt64Out = uInt64Out,
                FloatOut = floatOut,
                DoubleOut = doubleOut
            });
        }

        private ServiceResult OnScalarValue1Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            bool booleanIn,
            sbyte sByteIn,
            byte byteIn,
            short int16In,
            ushort uInt16In,
            int int32In,
            uint uInt32In,
            long int64In,
            ulong uInt64In,
            float floatIn,
            double doubleIn,
            ref bool booleanOut,
            ref sbyte sByteOut,
            ref byte byteOut,
            ref short int16Out,
            ref ushort uInt16Out,
            ref int int32Out,
            ref uint uInt32Out,
            ref long int64Out,
            ref ulong uInt64Out,
            ref float floatOut,
            ref double doubleOut)
        {
            booleanOut = booleanIn;
            sByteOut = sByteIn;
            byteOut = byteIn;
            int16Out = int16In;
            uInt16Out = uInt16In;
            int32Out = int32In;
            uInt32Out = uInt32In;
            int64Out = int64In;
            uInt64Out = uInt64In;
            floatOut = floatIn;
            doubleOut = doubleIn;

            return ServiceResult.Good;
        }

        private ValueTask<ScalarValue2MethodStateResult> OnScalarValue2(
            NodeCallbackContext callContext,
            ScalarValue2MethodState method,
            NodeId objectId,
            string stringIn,
            DateTimeUtc dateTimeIn,
            Uuid guidIn,
            ByteString byteStringIn,
            XmlElement xmlElementIn,
            NodeId nodeIdIn,
            ExpandedNodeId expandedNodeIdIn,
            QualifiedName qualifiedNameIn,
            LocalizedText localizedTextIn,
            StatusCode statusCodeIn)
        {
            string stringOut = default!;
            DateTimeUtc dateTimeOut = default!;
            Uuid guidOut = default!;
            ByteString byteStringOut = default!;
            XmlElement xmlElementOut = default!;
            NodeId nodeIdOut = default!;
            ExpandedNodeId expandedNodeIdOut = default!;
            QualifiedName qualifiedNameOut = default!;
            LocalizedText localizedTextOut = default!;
            StatusCode statusCodeOut = default!;
            ServiceResult result = OnScalarValue2Core(
                callContext.SystemContext,
                method,
                objectId,
                stringIn,
                dateTimeIn,
                guidIn,
                byteStringIn,
                xmlElementIn,
                nodeIdIn,
                expandedNodeIdIn,
                qualifiedNameIn,
                localizedTextIn,
                statusCodeIn,
                ref stringOut,
                ref dateTimeOut,
                ref guidOut,
                ref byteStringOut,
                ref xmlElementOut,
                ref nodeIdOut,
                ref expandedNodeIdOut,
                ref qualifiedNameOut,
                ref localizedTextOut,
                ref statusCodeOut);
            return new ValueTask<ScalarValue2MethodStateResult>(new ScalarValue2MethodStateResult
            {
                ServiceResult = result,
                StringOut = stringOut,
                DateTimeOut = dateTimeOut,
                GuidOut = guidOut,
                ByteStringOut = byteStringOut,
                XmlElementOut = xmlElementOut,
                NodeIdOut = nodeIdOut,
                ExpandedNodeIdOut = expandedNodeIdOut,
                QualifiedNameOut = qualifiedNameOut,
                LocalizedTextOut = localizedTextOut,
                StatusCodeOut = statusCodeOut
            });
        }

        private ServiceResult OnScalarValue2Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            string stringIn,
            DateTimeUtc dateTimeIn,
            Uuid guidIn,
            ByteString byteStringIn,
            XmlElement xmlElementIn,
            NodeId nodeIdIn,
            ExpandedNodeId expandedNodeIdIn,
            QualifiedName qualifiedNameIn,
            LocalizedText localizedTextIn,
            StatusCode statusCodeIn,
            ref string stringOut,
            ref DateTimeUtc dateTimeOut,
            ref Uuid guidOut,
            ref ByteString byteStringOut,
            ref XmlElement xmlElementOut,
            ref NodeId nodeIdOut,
            ref ExpandedNodeId expandedNodeIdOut,
            ref QualifiedName qualifiedNameOut,
            ref LocalizedText localizedTextOut,
            ref StatusCode statusCodeOut)
        {
            stringOut = stringIn;
            dateTimeOut = dateTimeIn;
            guidOut = guidIn;
            byteStringOut = byteStringIn;
            xmlElementOut = xmlElementIn;
            nodeIdOut = nodeIdIn;
            expandedNodeIdOut = expandedNodeIdIn;
            qualifiedNameOut = qualifiedNameIn;
            localizedTextOut = localizedTextIn;
            statusCodeOut = statusCodeIn;

            return ServiceResult.Good;
        }

        private ValueTask<ScalarValue3MethodStateResult> OnScalarValue3(
            NodeCallbackContext callContext,
            ScalarValue3MethodState method,
            NodeId objectId,
            Variant variantIn,
            int enumerationIn,
            ExtensionObject structureIn)
        {
            Variant variantOut = default!;
            int enumerationOut = default!;
            ExtensionObject structureOut = default!;
            ServiceResult result = OnScalarValue3Core(
                callContext.SystemContext,
                method,
                objectId,
                variantIn,
                enumerationIn,
                structureIn,
                ref variantOut,
                ref enumerationOut,
                ref structureOut);
            return new ValueTask<ScalarValue3MethodStateResult>(new ScalarValue3MethodStateResult
            {
                ServiceResult = result,
                VariantOut = variantOut,
                EnumerationOut = enumerationOut,
                StructureOut = structureOut
            });
        }

        private ServiceResult OnScalarValue3Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            Variant variantIn,
            int enumerationIn,
            ExtensionObject structureIn,
            ref Variant variantOut,
            ref int enumerationOut,
            ref ExtensionObject structureOut)
        {
            variantOut = variantIn;
            enumerationOut = enumerationIn;
            structureOut = structureIn;

            return ServiceResult.Good;
        }

        private ValueTask<ArrayValue1MethodStateResult> OnArrayValue1(
            NodeCallbackContext callContext,
            ArrayValue1MethodState method,
            NodeId objectId,
            ArrayOf<bool> booleanIn,
            ArrayOf<sbyte> sByteIn,
            ArrayOf<byte> byteIn,
            ArrayOf<short> int16In,
            ArrayOf<ushort> uInt16In,
            ArrayOf<int> int32In,
            ArrayOf<uint> uInt32In,
            ArrayOf<long> int64In,
            ArrayOf<ulong> uInt64In,
            ArrayOf<float> floatIn,
            ArrayOf<double> doubleIn)
        {
            ArrayOf<bool> booleanOut = default!;
            ArrayOf<sbyte> sByteOut = default!;
            ArrayOf<byte> byteOut = default!;
            ArrayOf<short> int16Out = default!;
            ArrayOf<ushort> uInt16Out = default!;
            ArrayOf<int> int32Out = default!;
            ArrayOf<uint> uInt32Out = default!;
            ArrayOf<long> int64Out = default!;
            ArrayOf<ulong> uInt64Out = default!;
            ArrayOf<float> floatOut = default!;
            ArrayOf<double> doubleOut = default!;
            ServiceResult result = OnArrayValue1Core(
                callContext.SystemContext,
                method,
                objectId,
                booleanIn,
                sByteIn,
                byteIn,
                int16In,
                uInt16In,
                int32In,
                uInt32In,
                int64In,
                uInt64In,
                floatIn,
                doubleIn,
                ref booleanOut,
                ref sByteOut,
                ref byteOut,
                ref int16Out,
                ref uInt16Out,
                ref int32Out,
                ref uInt32Out,
                ref int64Out,
                ref uInt64Out,
                ref floatOut,
                ref doubleOut);
            return new ValueTask<ArrayValue1MethodStateResult>(new ArrayValue1MethodStateResult
            {
                ServiceResult = result,
                BooleanOut = booleanOut,
                SByteOut = sByteOut,
                ByteOut = byteOut,
                Int16Out = int16Out,
                UInt16Out = uInt16Out,
                Int32Out = int32Out,
                UInt32Out = uInt32Out,
                Int64Out = int64Out,
                UInt64Out = uInt64Out,
                FloatOut = floatOut,
                DoubleOut = doubleOut
            });
        }

        private ServiceResult OnArrayValue1Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<bool> booleanIn,
            ArrayOf<sbyte> sByteIn,
            ArrayOf<byte> byteIn,
            ArrayOf<short> int16In,
            ArrayOf<ushort> uInt16In,
            ArrayOf<int> int32In,
            ArrayOf<uint> uInt32In,
            ArrayOf<long> int64In,
            ArrayOf<ulong> uInt64In,
            ArrayOf<float> floatIn,
            ArrayOf<double> doubleIn,
            ref ArrayOf<bool> booleanOut,
            ref ArrayOf<sbyte> sByteOut,
            ref ArrayOf<byte> byteOut,
            ref ArrayOf<short> int16Out,
            ref ArrayOf<ushort> uInt16Out,
            ref ArrayOf<int> int32Out,
            ref ArrayOf<uint> uInt32Out,
            ref ArrayOf<long> int64Out,
            ref ArrayOf<ulong> uInt64Out,
            ref ArrayOf<float> floatOut,
            ref ArrayOf<double> doubleOut)
        {
            booleanOut = booleanIn;
            sByteOut = sByteIn;
            byteOut = byteIn;
            int16Out = int16In;
            uInt16Out = uInt16In;
            int32Out = int32In;
            uInt32Out = uInt32In;
            int64Out = int64In;
            uInt64Out = uInt64In;
            floatOut = floatIn;
            doubleOut = doubleIn;

            return ServiceResult.Good;
        }

        private ValueTask<ArrayValue2MethodStateResult> OnArrayValue2(
            NodeCallbackContext callContext,
            ArrayValue2MethodState method,
            NodeId objectId,
            ArrayOf<string> stringIn,
            ArrayOf<DateTimeUtc> dateTimeIn,
            ArrayOf<Uuid> guidIn,
            ArrayOf<ByteString> byteStringIn,
            ArrayOf<XmlElement> xmlElementIn,
            ArrayOf<NodeId> nodeIdIn,
            ArrayOf<ExpandedNodeId> expandedNodeIdIn,
            ArrayOf<QualifiedName> qualifiedNameIn,
            ArrayOf<LocalizedText> localizedTextIn,
            ArrayOf<StatusCode> statusCodeIn)
        {
            ArrayOf<string> stringOut = default!;
            ArrayOf<DateTimeUtc> dateTimeOut = default!;
            ArrayOf<Uuid> guidOut = default!;
            ArrayOf<ByteString> byteStringOut = default!;
            ArrayOf<XmlElement> xmlElementOut = default!;
            ArrayOf<NodeId> nodeIdOut = default!;
            ArrayOf<ExpandedNodeId> expandedNodeIdOut = default!;
            ArrayOf<QualifiedName> qualifiedNameOut = default!;
            ArrayOf<LocalizedText> localizedTextOut = default!;
            ArrayOf<StatusCode> statusCodeOut = default!;
            ServiceResult result = OnArrayValue2Core(
                callContext.SystemContext,
                method,
                objectId,
                stringIn,
                dateTimeIn,
                guidIn,
                byteStringIn,
                xmlElementIn,
                nodeIdIn,
                expandedNodeIdIn,
                qualifiedNameIn,
                localizedTextIn,
                statusCodeIn,
                ref stringOut,
                ref dateTimeOut,
                ref guidOut,
                ref byteStringOut,
                ref xmlElementOut,
                ref nodeIdOut,
                ref expandedNodeIdOut,
                ref qualifiedNameOut,
                ref localizedTextOut,
                ref statusCodeOut);
            return new ValueTask<ArrayValue2MethodStateResult>(new ArrayValue2MethodStateResult
            {
                ServiceResult = result,
                StringOut = stringOut,
                DateTimeOut = dateTimeOut,
                GuidOut = guidOut,
                ByteStringOut = byteStringOut,
                XmlElementOut = xmlElementOut,
                NodeIdOut = nodeIdOut,
                ExpandedNodeIdOut = expandedNodeIdOut,
                QualifiedNameOut = qualifiedNameOut,
                LocalizedTextOut = localizedTextOut,
                StatusCodeOut = statusCodeOut
            });
        }

        private ServiceResult OnArrayValue2Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<string> stringIn,
            ArrayOf<DateTimeUtc> dateTimeIn,
            ArrayOf<Uuid> guidIn,
            ArrayOf<ByteString> byteStringIn,
            ArrayOf<XmlElement> xmlElementIn,
            ArrayOf<NodeId> nodeIdIn,
            ArrayOf<ExpandedNodeId> expandedNodeIdIn,
            ArrayOf<QualifiedName> qualifiedNameIn,
            ArrayOf<LocalizedText> localizedTextIn,
            ArrayOf<StatusCode> statusCodeIn,
            ref ArrayOf<string> stringOut,
            ref ArrayOf<DateTimeUtc> dateTimeOut,
            ref ArrayOf<Uuid> guidOut,
            ref ArrayOf<ByteString> byteStringOut,
            ref ArrayOf<XmlElement> xmlElementOut,
            ref ArrayOf<NodeId> nodeIdOut,
            ref ArrayOf<ExpandedNodeId> expandedNodeIdOut,
            ref ArrayOf<QualifiedName> qualifiedNameOut,
            ref ArrayOf<LocalizedText> localizedTextOut,
            ref ArrayOf<StatusCode> statusCodeOut)
        {
            stringOut = stringIn;
            dateTimeOut = dateTimeIn;
            guidOut = guidIn;
            byteStringOut = byteStringIn;
            xmlElementOut = xmlElementIn;
            nodeIdOut = nodeIdIn;
            expandedNodeIdOut = expandedNodeIdIn;
            qualifiedNameOut = qualifiedNameIn;
            localizedTextOut = localizedTextIn;
            statusCodeOut = statusCodeIn;

            return ServiceResult.Good;
        }

        private ValueTask<ArrayValue3MethodStateResult> OnArrayValue3(
            NodeCallbackContext callContext,
            ArrayValue3MethodState method,
            NodeId objectId,
            ArrayOf<Variant> variantIn,
            ArrayOf<int> enumerationIn,
            ArrayOf<ExtensionObject> structureIn)
        {
            ArrayOf<Variant> variantOut = default!;
            ArrayOf<int> enumerationOut = default!;
            ArrayOf<ExtensionObject> structureOut = default!;
            ServiceResult result = OnArrayValue3Core(
                callContext.SystemContext,
                method,
                objectId,
                variantIn,
                enumerationIn,
                structureIn,
                ref variantOut,
                ref enumerationOut,
                ref structureOut);
            return new ValueTask<ArrayValue3MethodStateResult>(new ArrayValue3MethodStateResult
            {
                ServiceResult = result,
                VariantOut = variantOut,
                EnumerationOut = enumerationOut,
                StructureOut = structureOut
            });
        }

        private ServiceResult OnArrayValue3Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<Variant> variantIn,
            ArrayOf<int> enumerationIn,
            ArrayOf<ExtensionObject> structureIn,
            ref ArrayOf<Variant> variantOut,
            ref ArrayOf<int> enumerationOut,
            ref ArrayOf<ExtensionObject> structureOut)
        {
            variantOut = variantIn;
            enumerationOut = enumerationIn;
            structureOut = structureIn;

            return ServiceResult.Good;
        }

        private ValueTask<UserScalarValue1MethodStateResult> OnUserScalarValue1(
            NodeCallbackContext callContext,
            UserScalarValue1MethodState method,
            NodeId objectId,
            bool booleanIn,
            sbyte sByteIn,
            byte byteIn,
            short int16In,
            ushort uInt16In,
            int int32In,
            uint uInt32In,
            long int64In,
            ulong uInt64In,
            float floatIn,
            double doubleIn,
            string stringIn)
        {
            bool booleanOut = default!;
            sbyte sByteOut = default!;
            byte byteOut = default!;
            short int16Out = default!;
            ushort uInt16Out = default!;
            int int32Out = default!;
            uint uInt32Out = default!;
            long int64Out = default!;
            ulong uInt64Out = default!;
            float floatOut = default!;
            double doubleOut = default!;
            string stringOut = default!;
            ServiceResult result = OnUserScalarValue1Core(
                callContext.SystemContext,
                method,
                objectId,
                booleanIn,
                sByteIn,
                byteIn,
                int16In,
                uInt16In,
                int32In,
                uInt32In,
                int64In,
                uInt64In,
                floatIn,
                doubleIn,
                stringIn,
                ref booleanOut,
                ref sByteOut,
                ref byteOut,
                ref int16Out,
                ref uInt16Out,
                ref int32Out,
                ref uInt32Out,
                ref int64Out,
                ref uInt64Out,
                ref floatOut,
                ref doubleOut,
                ref stringOut);
            return new ValueTask<UserScalarValue1MethodStateResult>(new UserScalarValue1MethodStateResult
            {
                ServiceResult = result,
                BooleanOut = booleanOut,
                SByteOut = sByteOut,
                ByteOut = byteOut,
                Int16Out = int16Out,
                UInt16Out = uInt16Out,
                Int32Out = int32Out,
                UInt32Out = uInt32Out,
                Int64Out = int64Out,
                UInt64Out = uInt64Out,
                FloatOut = floatOut,
                DoubleOut = doubleOut,
                StringOut = stringOut
            });
        }

        private ServiceResult OnUserScalarValue1Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            bool booleanIn,
            sbyte sByteIn,
            byte byteIn,
            short int16In,
            ushort uInt16In,
            int int32In,
            uint uInt32In,
            long int64In,
            ulong uInt64In,
            float floatIn,
            double doubleIn,
            string stringIn,
            ref bool booleanOut,
            ref sbyte sByteOut,
            ref byte byteOut,
            ref short int16Out,
            ref ushort uInt16Out,
            ref int int32Out,
            ref uint uInt32Out,
            ref long int64Out,
            ref ulong uInt64Out,
            ref float floatOut,
            ref double doubleOut,
            ref string stringOut)
        {
            booleanOut = booleanIn;
            sByteOut = sByteIn;
            byteOut = byteIn;
            int16Out = int16In;
            uInt16Out = uInt16In;
            int32Out = int32In;
            uInt32Out = uInt32In;
            int64Out = int64In;
            uInt64Out = uInt64In;
            floatOut = floatIn;
            doubleOut = doubleIn;
            stringOut = stringIn;

            return ServiceResult.Good;
        }

        private ValueTask<UserScalarValue2MethodStateResult> OnUserScalarValue2(
            NodeCallbackContext callContext,
            UserScalarValue2MethodState method,
            NodeId objectId,
            DateTimeUtc dateTimeIn,
            Uuid guidIn,
            ByteString byteStringIn,
            XmlElement xmlElementIn,
            NodeId nodeIdIn,
            ExpandedNodeId expandedNodeIdIn,
            QualifiedName qualifiedNameIn,
            LocalizedText localizedTextIn,
            StatusCode statusCodeIn,
            Variant variantIn)
        {
            DateTimeUtc dateTimeOut = default!;
            Uuid guidOut = default!;
            ByteString byteStringOut = default!;
            XmlElement xmlElementOut = default!;
            NodeId nodeIdOut = default!;
            ExpandedNodeId expandedNodeIdOut = default!;
            QualifiedName qualifiedNameOut = default!;
            LocalizedText localizedTextOut = default!;
            StatusCode statusCodeOut = default!;
            Variant variantOut = default!;
            ServiceResult result = OnUserScalarValue2Core(
                callContext.SystemContext,
                method,
                objectId,
                dateTimeIn,
                guidIn,
                byteStringIn,
                xmlElementIn,
                nodeIdIn,
                expandedNodeIdIn,
                qualifiedNameIn,
                localizedTextIn,
                statusCodeIn,
                variantIn,
                ref dateTimeOut,
                ref guidOut,
                ref byteStringOut,
                ref xmlElementOut,
                ref nodeIdOut,
                ref expandedNodeIdOut,
                ref qualifiedNameOut,
                ref localizedTextOut,
                ref statusCodeOut,
                ref variantOut);
            return new ValueTask<UserScalarValue2MethodStateResult>(new UserScalarValue2MethodStateResult
            {
                ServiceResult = result,
                DateTimeOut = dateTimeOut,
                GuidOut = guidOut,
                ByteStringOut = byteStringOut,
                XmlElementOut = xmlElementOut,
                NodeIdOut = nodeIdOut,
                ExpandedNodeIdOut = expandedNodeIdOut,
                QualifiedNameOut = qualifiedNameOut,
                LocalizedTextOut = localizedTextOut,
                StatusCodeOut = statusCodeOut,
                VariantOut = variantOut
            });
        }

        private ServiceResult OnUserScalarValue2Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            DateTimeUtc dateTimeIn,
            Uuid guidIn,
            ByteString byteStringIn,
            XmlElement xmlElementIn,
            NodeId nodeIdIn,
            ExpandedNodeId expandedNodeIdIn,
            QualifiedName qualifiedNameIn,
            LocalizedText localizedTextIn,
            StatusCode statusCodeIn,
            Variant variantIn,
            ref DateTimeUtc dateTimeOut,
            ref Uuid guidOut,
            ref ByteString byteStringOut,
            ref XmlElement xmlElementOut,
            ref NodeId nodeIdOut,
            ref ExpandedNodeId expandedNodeIdOut,
            ref QualifiedName qualifiedNameOut,
            ref LocalizedText localizedTextOut,
            ref StatusCode statusCodeOut,
            ref Variant variantOut)
        {
            dateTimeOut = dateTimeIn;
            guidOut = guidIn;
            byteStringOut = byteStringIn;
            xmlElementOut = xmlElementIn;
            nodeIdOut = nodeIdIn;
            expandedNodeIdOut = expandedNodeIdIn;
            qualifiedNameOut = qualifiedNameIn;
            localizedTextOut = localizedTextIn;
            statusCodeOut = statusCodeIn;
            variantOut = variantIn;

            return ServiceResult.Good;
        }

        private ValueTask<UserArrayValue1MethodStateResult> OnUserArrayValue1(
            NodeCallbackContext callContext,
            UserArrayValue1MethodState method,
            NodeId objectId,
            ArrayOf<bool> booleanIn,
            ArrayOf<sbyte> sByteIn,
            ArrayOf<byte> byteIn,
            ArrayOf<short> int16In,
            ArrayOf<ushort> uInt16In,
            ArrayOf<int> int32In,
            ArrayOf<uint> uInt32In,
            ArrayOf<long> int64In,
            ArrayOf<ulong> uInt64In,
            ArrayOf<float> floatIn,
            ArrayOf<double> doubleIn,
            ArrayOf<string> stringIn)
        {
            ArrayOf<bool> booleanOut = default!;
            ArrayOf<sbyte> sByteOut = default!;
            ArrayOf<byte> byteOut = default!;
            ArrayOf<short> int16Out = default!;
            ArrayOf<ushort> uInt16Out = default!;
            ArrayOf<int> int32Out = default!;
            ArrayOf<uint> uInt32Out = default!;
            ArrayOf<long> int64Out = default!;
            ArrayOf<ulong> uInt64Out = default!;
            ArrayOf<float> floatOut = default!;
            ArrayOf<double> doubleOut = default!;
            ArrayOf<string> stringOut = default!;
            ServiceResult result = OnUserArrayValue1Core(
                callContext.SystemContext,
                method,
                objectId,
                booleanIn,
                sByteIn,
                byteIn,
                int16In,
                uInt16In,
                int32In,
                uInt32In,
                int64In,
                uInt64In,
                floatIn,
                doubleIn,
                stringIn,
                ref booleanOut,
                ref sByteOut,
                ref byteOut,
                ref int16Out,
                ref uInt16Out,
                ref int32Out,
                ref uInt32Out,
                ref int64Out,
                ref uInt64Out,
                ref floatOut,
                ref doubleOut,
                ref stringOut);
            return new ValueTask<UserArrayValue1MethodStateResult>(new UserArrayValue1MethodStateResult
            {
                ServiceResult = result,
                BooleanOut = booleanOut,
                SByteOut = sByteOut,
                ByteOut = byteOut,
                Int16Out = int16Out,
                UInt16Out = uInt16Out,
                Int32Out = int32Out,
                UInt32Out = uInt32Out,
                Int64Out = int64Out,
                UInt64Out = uInt64Out,
                FloatOut = floatOut,
                DoubleOut = doubleOut,
                StringOut = stringOut
            });
        }

        private ServiceResult OnUserArrayValue1Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<bool> booleanIn,
            ArrayOf<sbyte> sByteIn,
            ArrayOf<byte> byteIn,
            ArrayOf<short> int16In,
            ArrayOf<ushort> uInt16In,
            ArrayOf<int> int32In,
            ArrayOf<uint> uInt32In,
            ArrayOf<long> int64In,
            ArrayOf<ulong> uInt64In,
            ArrayOf<float> floatIn,
            ArrayOf<double> doubleIn,
            ArrayOf<string> stringIn,
            ref ArrayOf<bool> booleanOut,
            ref ArrayOf<sbyte> sByteOut,
            ref ArrayOf<byte> byteOut,
            ref ArrayOf<short> int16Out,
            ref ArrayOf<ushort> uInt16Out,
            ref ArrayOf<int> int32Out,
            ref ArrayOf<uint> uInt32Out,
            ref ArrayOf<long> int64Out,
            ref ArrayOf<ulong> uInt64Out,
            ref ArrayOf<float> floatOut,
            ref ArrayOf<double> doubleOut,
            ref ArrayOf<string> stringOut)
        {
            booleanOut = booleanIn;
            sByteOut = sByteIn;
            byteOut = byteIn;
            int16Out = int16In;
            uInt16Out = uInt16In;
            int32Out = int32In;
            uInt32Out = uInt32In;
            int64Out = int64In;
            uInt64Out = uInt64In;
            floatOut = floatIn;
            doubleOut = doubleIn;
            stringOut = stringIn;

            return ServiceResult.Good;
        }

        private ValueTask<UserArrayValue2MethodStateResult> OnUserArrayValue2(
            NodeCallbackContext callContext,
            UserArrayValue2MethodState method,
            NodeId objectId,
            ArrayOf<DateTimeUtc> dateTimeIn,
            ArrayOf<Uuid> guidIn,
            ArrayOf<ByteString> byteStringIn,
            ArrayOf<XmlElement> xmlElementIn,
            ArrayOf<NodeId> nodeIdIn,
            ArrayOf<ExpandedNodeId> expandedNodeIdIn,
            ArrayOf<QualifiedName> qualifiedNameIn,
            ArrayOf<LocalizedText> localizedTextIn,
            ArrayOf<StatusCode> statusCodeIn,
            ArrayOf<Variant> variantIn)
        {
            ArrayOf<DateTimeUtc> dateTimeOut = default!;
            ArrayOf<Uuid> guidOut = default!;
            ArrayOf<ByteString> byteStringOut = default!;
            ArrayOf<XmlElement> xmlElementOut = default!;
            ArrayOf<NodeId> nodeIdOut = default!;
            ArrayOf<ExpandedNodeId> expandedNodeIdOut = default!;
            ArrayOf<QualifiedName> qualifiedNameOut = default!;
            ArrayOf<LocalizedText> localizedTextOut = default!;
            ArrayOf<StatusCode> statusCodeOut = default!;
            ArrayOf<Variant> variantOut = default!;
            ServiceResult result = OnUserArrayValue2Core(
                callContext.SystemContext,
                method,
                objectId,
                dateTimeIn,
                guidIn,
                byteStringIn,
                xmlElementIn,
                nodeIdIn,
                expandedNodeIdIn,
                qualifiedNameIn,
                localizedTextIn,
                statusCodeIn,
                variantIn,
                ref dateTimeOut,
                ref guidOut,
                ref byteStringOut,
                ref xmlElementOut,
                ref nodeIdOut,
                ref expandedNodeIdOut,
                ref qualifiedNameOut,
                ref localizedTextOut,
                ref statusCodeOut,
                ref variantOut);
            return new ValueTask<UserArrayValue2MethodStateResult>(new UserArrayValue2MethodStateResult
            {
                ServiceResult = result,
                DateTimeOut = dateTimeOut,
                GuidOut = guidOut,
                ByteStringOut = byteStringOut,
                XmlElementOut = xmlElementOut,
                NodeIdOut = nodeIdOut,
                ExpandedNodeIdOut = expandedNodeIdOut,
                QualifiedNameOut = qualifiedNameOut,
                LocalizedTextOut = localizedTextOut,
                StatusCodeOut = statusCodeOut,
                VariantOut = variantOut
            });
        }

        private ServiceResult OnUserArrayValue2Core(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ArrayOf<DateTimeUtc> dateTimeIn,
            ArrayOf<Uuid> guidIn,
            ArrayOf<ByteString> byteStringIn,
            ArrayOf<XmlElement> xmlElementIn,
            ArrayOf<NodeId> nodeIdIn,
            ArrayOf<ExpandedNodeId> expandedNodeIdIn,
            ArrayOf<QualifiedName> qualifiedNameIn,
            ArrayOf<LocalizedText> localizedTextIn,
            ArrayOf<StatusCode> statusCodeIn,
            ArrayOf<Variant> variantIn,
            ref ArrayOf<DateTimeUtc> dateTimeOut,
            ref ArrayOf<Uuid> guidOut,
            ref ArrayOf<ByteString> byteStringOut,
            ref ArrayOf<XmlElement> xmlElementOut,
            ref ArrayOf<NodeId> nodeIdOut,
            ref ArrayOf<ExpandedNodeId> expandedNodeIdOut,
            ref ArrayOf<QualifiedName> qualifiedNameOut,
            ref ArrayOf<LocalizedText> localizedTextOut,
            ref ArrayOf<StatusCode> statusCodeOut,
            ref ArrayOf<Variant> variantOut)
        {
            dateTimeOut = dateTimeIn;
            guidOut = guidIn;
            byteStringOut = byteStringIn;
            xmlElementOut = xmlElementIn;
            nodeIdOut = nodeIdIn;
            expandedNodeIdOut = expandedNodeIdIn;
            qualifiedNameOut = qualifiedNameIn;
            localizedTextOut = localizedTextIn;
            statusCodeOut = statusCodeIn;
            variantOut = variantIn;

            return ServiceResult.Good;
        }
    }
}
