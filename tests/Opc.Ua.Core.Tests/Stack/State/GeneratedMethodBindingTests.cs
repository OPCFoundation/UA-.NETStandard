// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Stack.State
{
    /// <summary>
    /// The typed <c>OnCall</c> of a generated method type reads through to the one
    /// untyped <see cref="MethodState.OnCall"/> slot.
    /// </summary>
    [TestFixture]
    [Category("NodeState")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class GeneratedMethodBindingTests
    {
        [Test]
        public void TypedBindingIsReportedWhileItOwnsTheSlot()
        {
            var method = new AddCommentMethodState(null);
            AddCommentMethodStateMethodCallHandler handler = s_typedHandler;

            method.OnCall = handler;

            Assert.That(method.OnCall, Is.SameAs(handler));
            Assert.That(((MethodState)method).OnCall, Is.Not.Null);
        }

        [Test]
        public void TypedBindingIsNullAfterTheUntypedSlotIsReplaced()
        {
            var method = new AddCommentMethodState(null) { OnCall = s_typedHandler };
            MethodCallHandler untyped = (_, _) => new ValueTask<ServiceResult>(ServiceResult.Good);

            ((MethodState)method).OnCall = untyped;

            Assert.That(method.OnCall, Is.Null);
            Assert.That(((MethodState)method).OnCall, Is.SameAs(untyped));
        }

        [Test]
        public void TypedBindingIsNullAfterTheUntypedSlotIsCleared()
        {
            var method = new AddCommentMethodState(null) { OnCall = s_typedHandler };

            ((MethodState)method).OnCall = null;

            Assert.That(method.OnCall, Is.Null);
        }

        [Test]
        public void TypedBindingSurvivesBeingMarkedAsDefault()
        {
            var method = new AddCommentMethodState(null) { OnCall = s_typedHandler };

            method.MarkOnCallAsDefault();

            Assert.That(method.HasDefaultOnCall, Is.True);
            Assert.That(method.OnCall, Is.SameAs((AddCommentMethodStateMethodCallHandler)s_typedHandler));
        }

        [Test]
        public void SettingTheTypedBindingAgainRebindsTheSlot()
        {
            var method = new AddCommentMethodState(null) { OnCall = s_typedHandler };
            ((MethodState)method).OnCall = (_, _) => new ValueTask<ServiceResult>(ServiceResult.Good);

            method.OnCall = s_typedHandler;

            Assert.That(method.OnCall, Is.SameAs((AddCommentMethodStateMethodCallHandler)s_typedHandler));
        }

        [Test]
        public void ClearingTheTypedBindingClearsTheSlot()
        {
            var method = new AddCommentMethodState(null) { OnCall = s_typedHandler };

            method.OnCall = null;

            Assert.That(method.OnCall, Is.Null);
            Assert.That(((MethodState)method).OnCall, Is.Null);
        }

        private static readonly AddCommentMethodStateMethodCallHandler s_typedHandler =
            (_, _, _, _, _) => new ValueTask<AddCommentMethodStateResult>(StatusCodes.Good);
    }
}
