// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Opc.Ua.AutoID.Server
{
    public sealed partial class AutoIdReader
    {
        /// <summary>
        /// Wires the method nodes of the device to the reader. Called once, after the device is
        /// registered, for the methods the builder instantiated.
        /// </summary>
        internal void Bind()
        {
            BindAcquisitionValues();
            BindScanMethods();
            BindDeviceMethods();
            BindParameters();
            BindDiagnostics();
            switch (Device)
            {
                case RfidReaderDeviceState rfid:
                    BindRfid(rfid);
                    break;
                case RtlsDeviceState rtls:
                    BindRtls(rtls);
                    break;
            }
        }

        /// <summary>
        /// Reads each acquisition value, quality and timestamp under its publication lock.
        /// </summary>
        private void BindAcquisitionValues()
        {
            if (Device.LastScanData != null)
            {
                Device.LastScanData.ValueSource = new CallbackValueSource(ReadCachedValueAsync);
            }
            if (Device.LastScanTimestamp != null)
            {
                Device.LastScanTimestamp.ValueSource = new CallbackValueSource(ReadCachedValueAsync);
            }
            if (Device is RfidReaderDeviceState rfid)
            {
                if (rfid.LastScanAntenna != null)
                {
                    rfid.LastScanAntenna.ValueSource = new CallbackValueSource(ReadCachedValueAsync);
                }
                if (rfid.LastScanRSSI != null)
                {
                    rfid.LastScanRSSI.ValueSource = new CallbackValueSource(ReadCachedValueAsync);
                }
            }
        }

        private void BindScanMethods()
        {
            switch (Device)
            {
                case RfidReaderDeviceState { Scan: { } scan }:
                    scan.OnCall = async (callContext, method, objectId, setting) =>
                    {
                        ISystemContext context = callContext.SystemContext;
                        CancellationToken ct = callContext.CancellationToken;
                        ScanCallOutcome o = await ScanCoreAsync(context, setting, ct).ConfigureAwait(false);
                        return new ScanRfidReaderDeviceTypeMethodStateResult
                        {
                            ServiceResult = o.ServiceResult,
                            ResultsOut = ServiceResult.IsGood(o.ServiceResult) ? Cast<RfidScanResult>(o.Results) : default,
                            Status = o.Status
                        };
                    };
                    break;
                case OcrReaderDeviceState { Scan: { } scan }:
                    scan.OnCall = async (callContext, method, objectId, setting) =>
                    {
                        ISystemContext context = callContext.SystemContext;
                        CancellationToken ct = callContext.CancellationToken;
                        ScanCallOutcome o = await ScanCoreAsync(context, setting, ct).ConfigureAwait(false);
                        return new ScanOcrReaderDeviceTypeMethodStateResult
                        {
                            ServiceResult = o.ServiceResult,
                            ResultsOut = ServiceResult.IsGood(o.ServiceResult) ? Cast<OcrScanResult>(o.Results) : default,
                            Status = o.Status
                        };
                    };
                    break;
                case OpticalVerifierDeviceState { Scan: { } scan }:
                    scan.OnCall = async (callContext, method, objectId, setting) =>
                    {
                        ISystemContext context = callContext.SystemContext;
                        CancellationToken ct = callContext.CancellationToken;
                        ScanCallOutcome o = await ScanCoreAsync(context, setting, ct).ConfigureAwait(false);
                        return new ScanOpticalVerifierDeviceTypeMethodStateResult
                        {
                            ServiceResult = o.ServiceResult,
                            ResultsOut = ServiceResult.IsGood(o.ServiceResult)
                                ? Cast<OpticalVerifierScanResult>(o.Results)
                                : default,
                            Status = o.Status
                        };
                    };
                    break;
                case OpticalReaderDeviceState { Scan: { } scan }:
                    scan.OnCall = async (callContext, method, objectId, setting) =>
                    {
                        ISystemContext context = callContext.SystemContext;
                        CancellationToken ct = callContext.CancellationToken;
                        ScanCallOutcome o = await ScanCoreAsync(context, setting, ct).ConfigureAwait(false);
                        return new ScanOpticalReaderDeviceTypeMethodStateResult
                        {
                            ServiceResult = o.ServiceResult,
                            ResultsOut = ServiceResult.IsGood(o.ServiceResult)
                                ? Cast<OpticalScanResult>(o.Results)
                                : default,
                            Status = o.Status
                        };
                    };
                    break;
                case RtlsDeviceState { Scan: { } scan }:
                    scan.OnCall = async (callContext, method, objectId, setting) =>
                    {
                        ISystemContext context = callContext.SystemContext;
                        CancellationToken ct = callContext.CancellationToken;
                        ScanCallOutcome o = await ScanCoreAsync(context, setting, ct).ConfigureAwait(false);
                        return new ScanRtlsDeviceTypeMethodStateResult
                        {
                            ServiceResult = o.ServiceResult,
                            ResultsOut = ServiceResult.IsGood(o.ServiceResult)
                                ? Cast<RtlsLocationResult>(o.Results)
                                : default,
                            Status = o.Status
                        };
                    };
                    break;
            }
        }

        private void BindDeviceMethods()
        {
            Device.ScanStart?.OnCall = async (callContext, method, objectId, settings) =>
                {
                    ISystemContext context = callContext.SystemContext;
                    CancellationToken ct = callContext.CancellationToken;
                    (ServiceResult service, AutoIdOperationStatusEnumeration status) =
                        await ScanStartCoreAsync(context, settings, ct).ConfigureAwait(false);
                    return new ScanStartMethodStateResult { ServiceResult = service, Status = status };
                };
            Device.ScanStop?.OnCall = (context, _) => ScanStopCoreAsync(context.CancellationToken);
            Device.GetDeviceLocation?.OnCall = (context, method, objectId, locationType) =>
                    GetDeviceLocationCallAsync(locationType);
        }

        private void BindRfid(RfidReaderDeviceState rfid)
        {
            rfid.ReadTag?.OnCall = (context, method, objectId, identifier, codeType, region, offset, length, password) =>
                    ReadTagCallAsync(context, identifier, codeType, region, offset, length, password);
            rfid.WriteTag?.OnCall = (context, method, objectId, identifier, codeType, region, offset, data, password) =>
                    WriteTagCallAsync(context, identifier, codeType, region, offset, data, password);
            rfid.WriteTagID?.OnCall = (context, method, objectId, identifier, codeType, newUId, afi, toggle, password) =>
                    WriteTagIdCallAsync(context, identifier, codeType, newUId, afi, toggle, password);
            rfid.KillTag?.OnCall = (context, method, objectId, identifier, codeType, killPassword) =>
                    KillTagCallAsync(context, identifier, codeType, killPassword);
            rfid.LockTag?.OnCall = (context, method, objectId, identifier, codeType, password, region, lockOperation, offset, length) =>
                    LockTagCallAsync(context, identifier, codeType, password, region, lockOperation, offset, length);
            rfid.SetTagPassword?.OnCall = (context, method, objectId, identifier, codeType, passwordType, accessPassword, newPassword) =>
                    SetTagPasswordCallAsync(context, identifier, codeType, passwordType, accessPassword, newPassword);
        }

        private void BindRtls(RtlsDeviceState rtls)
        {
            rtls.GetLocation?.OnCall = (context, method, objectId, identifier, locationType, codeType) =>
                    GetLocationCallAsync(context, identifier, locationType, codeType);
            rtls.GetSupportedLocationTypes?.OnCall = (context, method, objectId) =>
                    GetSupportedLocationTypesCallAsync();
        }
    }
}
