// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Linq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.Encoders
{
    /// <summary>
    /// The arrays of structures that a decoder rents for the deferred bodies of
    /// Publish notifications, and the structures it decodes into existing instances.
    /// </summary>
    [TestFixture]
    [Category("Encoders")]
    [Parallelizable(ParallelScope.All)]
    public class RentedArraysTests
    {
        [Test]
        public void ReturnClearsTheWrittenElementsOfEveryArray()
        {
            // element types that no other test rents, so the arrays stay in the
            // pool untouched after they are returned
            var rentedArrays = new RentedArrays();
            Marker[] first = ArrayPool<Marker>.Shared.Rent(3);
            MarkerValue[] second = ArrayPool<MarkerValue>.Shared.Rent(3);
            Marker[] third = ArrayPool<Marker>.Shared.Rent(2);
            first.AsSpan().Fill(new Marker());
            second.AsSpan().Fill(new MarkerValue(1));
            third.AsSpan().Fill(new Marker());
            rentedArrays.Add(first, 2);
            rentedArrays.Add(second, 3);
            rentedArrays.Add(third, 1);

            rentedArrays.ReturnRentedArrays();

            Assert.That(first[0], Is.Null);
            Assert.That(first[1], Is.Null);
            Assert.That(first[2], Is.Not.Null);
            Assert.That(second.Take(3), Is.All.EqualTo(default(MarkerValue)));
            Assert.That(third[0], Is.Null);
            Assert.That(third[1], Is.Not.Null);
        }

        [Test]
        public void ForgottenArraysAreNotClearedOrReturnedAgain()
        {
            var rentedArrays = new RentedArrays();
            string[] first = ["a"];
            string[] second = ["b"];
            rentedArrays.Add(first, 1);
            rentedArrays.Add(second, 1);

            rentedArrays.ForgetRentedArrays();
            rentedArrays.ReturnRentedArrays();

            Assert.That(first[0], Is.EqualTo("a"));
            Assert.That(second[0], Is.EqualTo("b"));
        }

        [TestCase(-1)]
        [TestCase(0)]
        [TestCase(3)]
        [TestCase(3000)]
        public void RentedArrayOfStructuresDecodesLikeAnAllocatedOne(int length)
        {
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(
                NUnitTelemetryContext.Create());
            ArrayOf<EventFieldList> values = CreateValues(length);
            byte[] encoded;
            using (var encoder = new BinaryEncoder(context))
            {
                encoder.WriteEncodeableArray(null, values);
                encoded = encoder.CloseAndReturnBuffer()!;
            }

            var rentedArrays = new RentedArrays();
            using var decoder = new BinaryDecoder(encoded, context);
            decoder.RentStructureArrays(rentedArrays);
            ArrayOf<EventFieldList> decoded = decoder.ReadEncodeableArray<EventFieldList>(null);

            Assert.That(decoded.IsNull, Is.EqualTo(length == -1));
            Assert.That(decoded.Count, Is.EqualTo(length == -1 ? 0 : length));
            for (int ii = 0; ii < decoded.Count; ii++)
            {
                Assert.That(decoded[ii].ClientHandle, Is.EqualTo((uint)ii));
            }
            rentedArrays.ReturnRentedArrays();
        }

        [Test]
        public void DecodingIntoAnExistingInstanceReusesIt()
        {
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(
                NUnitTelemetryContext.Create());
            byte[] encoded = EncodeOne(context, 7);
            var existing = new EventNotificationList { Events = [new EventFieldList()] };

            using var decoder = new BinaryDecoder(encoded, context);
            EventNotificationList decoded = decoder.ReadEncodeableInto(null, existing);

            Assert.That(decoded, Is.SameAs(existing));
            Assert.That(decoded.Events[0].ClientHandle, Is.EqualTo(7u));
        }

        [Test]
        public void DecodingWithoutAnExistingInstanceAllocatesOne()
        {
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(
                NUnitTelemetryContext.Create());
            byte[] encoded = EncodeOne(context, 7);

            using var decoder = new BinaryDecoder(encoded, context);
            EventNotificationList decoded = decoder.ReadEncodeableInto<EventNotificationList>(null, null);

            Assert.That(decoded, Is.Not.Null);
            Assert.That(decoded.Events[0].ClientHandle, Is.EqualTo(7u));
        }

        private static byte[] EncodeOne(ServiceMessageContext context, uint clientHandle)
        {
            using var encoder = new BinaryEncoder(context);
            encoder.WriteEncodeable(null, new EventNotificationList { Events = [new EventFieldList { ClientHandle = clientHandle }] });
            return encoder.CloseAndReturnBuffer()!;
        }

        private sealed class Marker;

        private readonly record struct MarkerValue(int Value);

        private static ArrayOf<EventFieldList> CreateValues(int length)
        {
            if (length < 0)
            {
                return default;
            }
            var values = new EventFieldList[length];
            for (int ii = 0; ii < length; ii++)
            {
                values[ii] = new EventFieldList { ClientHandle = (uint)ii };
            }
            return values;
        }
    }
}
