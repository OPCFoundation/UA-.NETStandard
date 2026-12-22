// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.WotCon.Bindings.Tests.Support
{
    /// <summary>
    /// A minimal in-process Modbus TCP server / simulator supporting the read and
    /// write function codes required by the WoT Modbus binding (FC 1/2/3/4/5/6/15/16).
    /// </summary>
    public sealed class TestModbusServer : IDisposable
    {
        public TestModbusServer()
        {
            m_listener = new TcpListener(IPAddress.Loopback, 0);
            m_listener.Start();
            Port = ((IPEndPoint)m_listener.LocalEndpoint).Port;
            m_loop = Task.Run(AcceptLoopAsync);
            ObserveLoopFaults(m_loop);
        }

        public int Port { get; }

        public ushort[] HoldingRegisters { get; } = new ushort[1024];

        public ushort[] InputRegisters { get; } = new ushort[1024];

        public bool[] Coils { get; } = new bool[2048];

        public bool[] DiscreteInputs { get; } = new bool[2048];

        public bool RejectConnections
        {
            get => Volatile.Read(ref m_rejectConnections) != 0;
            set => Volatile.Write(ref m_rejectConnections, value ? 1 : 0);
        }

        public int AcceptedConnectionCount => Volatile.Read(ref m_acceptedConnectionCount);

        public int LastFunctionCode => Volatile.Read(ref m_lastFunctionCode);

        public void DisconnectClients()
        {
            foreach (TcpClient client in m_clients.Values)
            {
                client.Close();
            }
        }

        public void Dispose()
        {
            Volatile.Write(ref m_stopped, 1);
            DisconnectClients();
#if NETFRAMEWORK
            m_listener.Stop();
#else
            m_listener.Dispose();
#endif
        }

        private async Task AcceptLoopAsync()
        {
            while (!IsStopped)
            {
                TcpClient client;
                try
                {
                    client = await m_listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    return;
                }
                int connectionId = Interlocked.Increment(ref m_acceptedConnectionCount);
                if (RejectConnections)
                {
                    client.Close();
                    continue;
                }
                m_clients[connectionId] = client;
                _ = ServeAsync(connectionId);
            }
        }

        private async Task ServeAsync(int connectionId)
        {
            try
            {
                if (!m_clients.TryGetValue(connectionId, out TcpClient? client))
                {
                    return;
                }
                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    try
                    {
                        while (!IsStopped)
                        {
                            byte[]? header = await ReadExactAsync(stream, 6).ConfigureAwait(false);
                            if (header is null)
                            {
                                return;
                            }
                            int length = (header[4] << 8) | header[5];
                            byte[]? rest = await ReadExactAsync(stream, length).ConfigureAwait(false);
                            if (rest is null)
                            {
                                return;
                            }
                            byte unit = rest[0];
                            byte[] pdu = new byte[rest.Length - 1];
                            Array.Copy(rest, 1, pdu, 0, pdu.Length);
                            byte[] responsePdu = Process(pdu);
                            byte[] frame = BuildFrame(header[0], header[1], unit, responsePdu);
                            await WriteFrameAsync(stream, frame).ConfigureAwait(false);
                        }
                    }
                    catch (System.IO.IOException)
                    {
                        // Client disconnected.
                    }
                    catch (ObjectDisposedException)
                    {
                        // Client disconnected.
                    }
                }
            }
            finally
            {
                m_clients.TryRemove(connectionId, out _);
            }
        }

        private byte[] Process(byte[] pdu)
        {
            byte function = pdu[0];
            Volatile.Write(ref m_lastFunctionCode, function);
            switch (function)
            {
                case 0x01:
                    return ReadBits(pdu, Coils, function);
                case 0x02:
                    return ReadBits(pdu, DiscreteInputs, function);
                case 0x03:
                    return ReadRegisters(pdu, HoldingRegisters, function);
                case 0x04:
                    return ReadRegisters(pdu, InputRegisters, function);
                case 0x05:
                {
                    int address = (pdu[1] << 8) | pdu[2];
                    Coils[address] = pdu[3] == 0xFF;
                    return [function, pdu[1], pdu[2], pdu[3], pdu[4]];
                }
                case 0x06:
                {
                    int address = (pdu[1] << 8) | pdu[2];
                    HoldingRegisters[address] = (ushort)((pdu[3] << 8) | pdu[4]);
                    return [function, pdu[1], pdu[2], pdu[3], pdu[4]];
                }
                case 0x0F:
                {
                    int address = (pdu[1] << 8) | pdu[2];
                    int quantity = (pdu[3] << 8) | pdu[4];
                    for (int i = 0; i < quantity; i++)
                    {
                        Coils[address + i] = (pdu[6 + (i / 8)] & (1 << (i % 8))) != 0;
                    }
                    return [function, pdu[1], pdu[2], pdu[3], pdu[4]];
                }
                case 0x10:
                {
                    int address = (pdu[1] << 8) | pdu[2];
                    int quantity = (pdu[3] << 8) | pdu[4];
                    for (int i = 0; i < quantity; i++)
                    {
                        HoldingRegisters[address + i] = (ushort)((pdu[6 + (i * 2)] << 8) | pdu[7 + (i * 2)]);
                    }
                    return [function, pdu[1], pdu[2], pdu[3], pdu[4]];
                }
                default:
                    return [(byte)(function | 0x80), 0x01];
            }
        }

        private static byte[] ReadRegisters(byte[] pdu, ushort[] store, byte function)
        {
            int address = (pdu[1] << 8) | pdu[2];
            int quantity = (pdu[3] << 8) | pdu[4];
            byte[] response = new byte[2 + (quantity * 2)];
            response[0] = function;
            response[1] = (byte)(quantity * 2);
            for (int i = 0; i < quantity; i++)
            {
                response[2 + (i * 2)] = (byte)(store[address + i] >> 8);
                response[3 + (i * 2)] = (byte)(store[address + i] & 0xFF);
            }
            return response;
        }

        private static byte[] ReadBits(byte[] pdu, bool[] store, byte function)
        {
            int address = (pdu[1] << 8) | pdu[2];
            int quantity = (pdu[3] << 8) | pdu[4];
            int byteCount = (quantity + 7) / 8;
            byte[] response = new byte[2 + byteCount];
            response[0] = function;
            response[1] = (byte)byteCount;
            for (int i = 0; i < quantity; i++)
            {
                if (store[address + i])
                {
                    response[2 + (i / 8)] |= (byte)(1 << (i % 8));
                }
            }
            return response;
        }

        private static byte[] BuildFrame(byte txnHi, byte txnLo, byte unit, byte[] pdu)
        {
            int length = pdu.Length + 1;
            byte[] frame = new byte[7 + pdu.Length];
            frame[0] = txnHi;
            frame[1] = txnLo;
            frame[2] = 0x00;
            frame[3] = 0x00;
            frame[4] = (byte)(length >> 8);
            frame[5] = (byte)(length & 0xFF);
            frame[6] = unit;
            Array.Copy(pdu, 0, frame, 7, pdu.Length);
            return frame;
        }

        /// <summary>
        /// Reads a complete request segment, or reports that the client disconnected.
        /// </summary>
        internal static async Task<byte[]?> ReadExactAsync(
            NetworkStream stream, int count, CancellationToken cancellationToken = default)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = await stream
#if NETFRAMEWORK
                    .ReadAsync(buffer, offset, count - offset, cancellationToken)
#else
                    .ReadAsync(buffer.AsMemory(offset, count - offset), cancellationToken)
#endif
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }
                offset += read;
            }
            return buffer;
        }

        /// <summary>
        /// Sends a complete response frame.
        /// </summary>
        internal static async ValueTask WriteFrameAsync(
            NetworkStream stream, byte[] frame, CancellationToken cancellationToken = default)
        {
#if NETFRAMEWORK
            await stream.WriteAsync(frame, 0, frame.Length, cancellationToken).ConfigureAwait(false);
#else
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
#endif
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private bool IsStopped => Volatile.Read(ref m_stopped) != 0;

        private static void ObserveLoopFaults(Task loop)
        {
            _ = loop.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private readonly TcpListener m_listener;
        private readonly Task m_loop;
        private readonly ConcurrentDictionary<int, TcpClient> m_clients = new();
        private int m_acceptedConnectionCount;
        private int m_lastFunctionCode;
        private int m_rejectConnections;
        private int m_stopped;
    }
}
