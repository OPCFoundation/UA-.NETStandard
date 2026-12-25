// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using Opc.Ua.Bindings.WebApi;
using Opc.Ua.Identity;

namespace Opc.Ua.Bindings.Https.WebApi.Tests.Authentication
{
    /// <summary>
    /// Unit tests for <see cref="JwtClaimSessionlessIdentityProvider"/>:
    /// the projection of JWT-style claims (<c>sub</c> / <c>scope</c> /
    /// <c>roles</c>) onto OPC UA <see cref="IUserIdentity"/> instances.
    /// </summary>
    [TestFixture]
    [Category("WebApiAuthentication")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class JwtClaimSessionlessIdentityProviderTests
    {
        private const string SampleJwt =
            "eyJhbGciOiJub25lIn0.eyJzdWIiOiJhbGljZSJ9.";

        /// <summary>
        /// CA1861: hoisted to static readonly so repeated test invocations do not
        /// re-allocate the same array argument.
        /// </summary>
        private static readonly string[] s_expectedScopes =
            ["read.values", "browse.address-space", "write.values"];

        private static readonly string[] s_expectedRoles =
            ["operator", "observer"];

        private static readonly string[] s_expectedCustomScopes =
            ["a", "b"];

        private static readonly string[] s_expectedCustomRoles =
            ["engineering", "qa"];

        [Test]
        public void UnauthenticatedReturnsNullByDefault()
        {
            var provider = new JwtClaimSessionlessIdentityProvider();
            var context = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity())
            };

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(identity, Is.Null);
        }

        [Test]
        public void WssUsesAuthenticatedIdentitiesForNameAndClaims()
        {
            DefaultHttpContext context = BuildContext(SampleJwt);
            context.Features.Set(new ValidatedWssBearerToken(null));
            context.User = new ClaimsPrincipal(
            [
                new ClaimsIdentity([new Claim(ClaimTypes.Name, "ignored"), new Claim("roles", "ignored")]),
                new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Name, "member", ClaimValueTypes.String, "issuer"),
                    new Claim("roles", "reader", ClaimValueTypes.String, "issuer")
                ], "Bearer")
            ]);

            IUserIdentity? identity = DefaultSessionlessIdentityProvider.Instance.Resolve(context);

            Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(identity), Is.EqualTo("member"));
            Assert.That(JwtClaimSessionlessIdentityProvider.GetRoles(identity),
                Is.EqualTo(new List<string> { "reader" }));
        }

        [TestCase("issuer-b", false)]
        [TestCase(null, false)]
        [TestCase("issuer-a", true)]
        public void WssDoesNotAssignRolesToAnotherIssuer(string? roleIssuer, bool accepted)
        {
            DefaultHttpContext context = BuildContext(SampleJwt, claims:
            [
                new Claim("iss", "issuer-a", ClaimValueTypes.String, "issuer-a"),
                new Claim("sub", "member", ClaimValueTypes.String, "issuer-a")
            ]);
            context.Features.Set(new ValidatedWssBearerToken(null));
            var second = new ClaimsIdentity(
                [new Claim("roles", "operator", ClaimValueTypes.String, roleIssuer)], "second");
            if (roleIssuer != null)
            {
                second.AddClaim(new Claim("iss", roleIssuer, ClaimValueTypes.String, roleIssuer));
            }
            context.User.AddIdentity(second);

            IUserIdentity? identity = DefaultSessionlessIdentityProvider.Instance.Resolve(context);

            if (accepted)
            {
                Assert.That(identity, Is.InstanceOf<IIdentityClaims>());
                Assert.That(((IIdentityClaims)identity!).Issuer, Is.EqualTo("issuer-a"));
                Assert.That(JwtClaimSessionlessIdentityProvider.GetRoles(identity), Does.Contain("operator"));
            }
            else
            {
                Assert.That(identity, Is.Null);
            }
        }

        [Test]
        public void WssRejectsUnattributedRoles([Values(null, "", " ")] string? subject)
        {
            const string issuer = "https://issuer.example";
            DefaultHttpContext context = BuildContext(SampleJwt, claims:
            [
                new Claim("iss", issuer, ClaimValueTypes.String, issuer),
                new Claim("roles", "Engineer", ClaimValueTypes.String, issuer)
            ]);
            if (subject != null)
            {
                ((ClaimsIdentity)context.User.Identity!).AddClaim(
                    new Claim("sub", subject, ClaimValueTypes.String, issuer));
            }
            context.Features.Set(new ValidatedWssBearerToken(null));
            Assert.That(DefaultSessionlessIdentityProvider.Instance.Resolve(context), Is.Null);
        }

        [Test]
        public void WssRawClaimsContainOnlyValuesAssertedByTheVerifiedAuthority()
        {
            const string issuer = "https://issuer.example";
            DefaultHttpContext context = BuildContext(SampleJwt, claims:
            [
                new Claim("iss", issuer, ClaimValueTypes.String, issuer),
                new Claim("sub", "member", ClaimValueTypes.String, issuer),
                new Claim("permission", "read", ClaimValueTypes.String, issuer),
                new Claim("permission", "write"),
                new Claim("other", "foreign", ClaimValueTypes.String, "other-issuer"),
                new Claim("local", "local-only")
            ]);
            context.Features.Set(new ValidatedWssBearerToken(null));

            var mapped = (IIdentityClaims)DefaultSessionlessIdentityProvider.Instance.Resolve(context)!;
            Assert.That(mapped.Claims["permission"], Is.EqualTo("read"));
            Assert.That(mapped.Claims.ContainsKey("local"), Is.False);
            Assert.That(mapped.Claims.ContainsKey("other"), Is.False);
        }

        [Test]
        public void LocallyAddedRoleDoesNotInheritJwtAuthority()
        {
            const string issuer = "https://issuer.example";
            DefaultHttpContext context = BuildContext(SampleJwt, claims:
            [
                new Claim("iss", issuer, ClaimValueTypes.String, issuer),
                new Claim("sub", "member", ClaimValueTypes.String, issuer),
                new Claim(ClaimTypes.Role, "Engineer")
            ]);
            context.Features.Set(new ValidatedWssBearerToken(null));

            Assert.That(DefaultSessionlessIdentityProvider.Instance.Resolve(context), Is.Null);
        }

        [Test]
        public void WssRejectsMixedClaimAuthorities(
            [Values("sub", ClaimTypes.NameIdentifier, "name", "scope", "groups", "roles")] string claimType,
            [Values] bool explicitIssuer)
        {
            DefaultHttpContext context = BuildContext(SampleJwt, claims:
            [
                new Claim("roles", "reader", ClaimValueTypes.String, "authority-a"),
                new Claim(claimType, "member", ClaimValueTypes.String, "authority-b")
            ]);
            if (explicitIssuer)
            {
                ((ClaimsIdentity)context.User.Identity!).AddClaim(
                    new Claim("iss", "authority-a", ClaimValueTypes.String, "authority-a"));
            }
            context.Features.Set(new ValidatedWssBearerToken(null));

            Assert.That(DefaultSessionlessIdentityProvider.Instance.Resolve(context), Is.Null);
        }

        [Test]
        public void WssAcceptsConsistentCustomClaimsWithoutAnIssuerClaim()
        {
            var provider = new JwtClaimSessionlessIdentityProvider(
                new JwtClaimSessionlessIdentityProviderOptions { SubjectClaim = "login", RolesClaim = "access" });
            DefaultHttpContext context = BuildContext(SampleJwt, claims:
            [
                new Claim("login", "member", ClaimValueTypes.String, "authority-a"),
                new Claim("access", "reader", ClaimValueTypes.String, "authority-a")
            ]);
            context.Features.Set(new ValidatedWssBearerToken(null));
            IUserIdentity? mapped = provider.Resolve(context);
            Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(mapped), Is.EqualTo("member"));
            var claims = (IIdentityClaims)mapped!;
            Assert.That(claims.Issuer, Is.EqualTo("authority-a"));
            Assert.That(claims.Claims["iss"], Is.EqualTo("authority-a"));
            context.User.AddIdentity(new ClaimsIdentity(
                [new Claim("login", "another", ClaimValueTypes.String, "authority-b")], "other"));
            Assert.That(provider.Resolve(context), Is.Null);
        }

        [Test]
        public void WssRejectsPrincipalWithNoAssertingAuthority()
        {
            DefaultHttpContext context = BuildContext(SampleJwt, claims: new Claim("sub", "member"));
            context.Features.Set(new ValidatedWssBearerToken(null));
            Assert.That(DefaultSessionlessIdentityProvider.Instance.Resolve(context), Is.Null);
        }

        [Test]
        public void UnauthenticatedReturnsAnonymousWhenConfigured()
        {
            var provider = new JwtClaimSessionlessIdentityProvider(
                new JwtClaimSessionlessIdentityProviderOptions
                {
                    ReturnAnonymousForUnauthenticated = true
                });
            var context = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity())
            };

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(identity, Is.Not.Null);
            Assert.That(identity!.TokenHandler.Token, Is.InstanceOf<AnonymousIdentityToken>());
        }

        [Test]
        public void AuthenticatedWithBearerHeaderProjectsIssuedToken()
        {
            var provider = new JwtClaimSessionlessIdentityProvider();
            DefaultHttpContext context = BuildContext(
                bearer: SampleJwt,
                claims: new Claim("sub", "alice"));

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(identity, Is.Not.Null);
            Assert.That(identity!.TokenHandler, Is.InstanceOf<IssuedIdentityTokenHandler>(),
                "Bearer-recovered identity must surface as an IssuedToken so the " +
                "server-side authenticator can re-introduce the JWT downstream.");
            var handler = (IssuedIdentityTokenHandler)identity.TokenHandler;
            Assert.That(handler.IssuedTokenType, Is.EqualTo(IssuedTokenType.JWT));
            Assert.That(handler.DecryptedTokenData, Is.Not.Null);
            Assert.That(Encoding.UTF8.GetString(handler.DecryptedTokenData!),
                Is.EqualTo(SampleJwt));
        }

        [Test]
        public void SubjectClaimSurfacesViaGetSubject()
        {
            var provider = new JwtClaimSessionlessIdentityProvider();
            DefaultHttpContext context = BuildContext(
                bearer: SampleJwt,
                claims: new Claim("sub", "alice"));

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(identity),
                Is.EqualTo("alice"));
        }

        [Test]
        public void MissingSubjectFallsBackToIdentityName()
        {
            var provider = new JwtClaimSessionlessIdentityProvider();
            DefaultHttpContext context = BuildContext(
                bearer: SampleJwt,
                identityName: "bob",
                claims: new Claim(ClaimTypes.Name, "bob"));

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(identity),
                Is.EqualTo("bob"),
                "Missing 'sub' claim must fall back to ClaimsIdentity.Name.");
        }

        [TestCase(false, "display-name")]
        [TestCase(true, "mapped-subject")]
        public void OnlyValidatedWssBearerOffersUseTheMappedSubjectFallback(bool companion, string expected)
        {
            var provider = new JwtClaimSessionlessIdentityProvider();
            DefaultHttpContext context = BuildContext(
                SampleJwt,
                "display-name",
                new Claim(ClaimTypes.Name, "display-name", ClaimValueTypes.String, "issuer"),
                new Claim(ClaimTypes.NameIdentifier, "mapped-subject", ClaimValueTypes.String, "issuer"));
            if (companion)
            {
                context.Features.Set(new ValidatedWssBearerToken(null));
            }

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(identity), Is.EqualTo(expected));
        }

        [Test]
        public void ScopeClaimSpaceSeparatedSplits()
        {
            var provider = new JwtClaimSessionlessIdentityProvider();
            DefaultHttpContext context = BuildContext(
                bearer: SampleJwt,
                claims:
                [
                    new Claim("sub", "alice"),
                    new Claim("scope", "read.values browse.address-space write.values")
                ]);

            IUserIdentity? identity = provider.Resolve(context);
            IReadOnlyList<string> scopes = JwtClaimSessionlessIdentityProvider.GetScopes(identity);

            Assert.That(scopes, Is.EquivalentTo(s_expectedScopes));
        }

        [Test]
        public void RolesRepeatedClaimAccumulates()
        {
            var provider = new JwtClaimSessionlessIdentityProvider();
            DefaultHttpContext context = BuildContext(
                bearer: SampleJwt,
                claims:
                [
                    new Claim("sub", "alice"),
                    new Claim("roles", "operator"),
                    new Claim("roles", "observer")
                ]);

            IUserIdentity? identity = provider.Resolve(context);
            IReadOnlyList<string> roles = JwtClaimSessionlessIdentityProvider.GetRoles(identity);

            Assert.That(roles, Is.EquivalentTo(s_expectedRoles));
        }

        [Test]
        public void RolesAlsoPicksUpClaimTypesRoleMappings()
        {
            // Some bearer middleware maps "roles" claims to ClaimTypes.Role.
            var provider = new JwtClaimSessionlessIdentityProvider();
            DefaultHttpContext context = BuildContext(
                bearer: SampleJwt,
                claims:
                [
                    new Claim("sub", "alice"),
                    new Claim(ClaimTypes.Role, "admin")
                ]);

            IUserIdentity? identity = provider.Resolve(context);
            IReadOnlyList<string> roles = JwtClaimSessionlessIdentityProvider.GetRoles(identity);

            Assert.That(roles, Does.Contain("admin"));
        }

        [Test]
        public void CustomClaimNameOverridesAreHonored()
        {
            var provider = new JwtClaimSessionlessIdentityProvider(
                new JwtClaimSessionlessIdentityProviderOptions
                {
                    SubjectClaim = "preferred_username",
                    ScopeClaim = "scp",
                    RolesClaim = "groups"
                });
            DefaultHttpContext context = BuildContext(
                bearer: SampleJwt,
                claims:
                [
                    new Claim("preferred_username", "carol"),
                    new Claim("scp", "a b"),
                    new Claim("groups", "engineering"),
                    new Claim("groups", "qa")
                ]);

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(JwtClaimSessionlessIdentityProvider.GetSubject(identity), Is.EqualTo("carol"));
            Assert.That(JwtClaimSessionlessIdentityProvider.GetScopes(identity),
                Is.EquivalentTo(s_expectedCustomScopes));
            Assert.That(JwtClaimSessionlessIdentityProvider.GetRoles(identity),
                Is.EquivalentTo(s_expectedCustomRoles));
        }

        [Test]
        public void TransformIdentityHookReplacesProjection()
        {
            var replacement = new UserIdentity();
            var provider = new JwtClaimSessionlessIdentityProvider(
                new JwtClaimSessionlessIdentityProviderOptions
                {
                    TransformIdentity = (ctx, principal, identity) => replacement
                });
            DefaultHttpContext context = BuildContext(
                bearer: SampleJwt,
                claims: new Claim("sub", "alice"));

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(identity, Is.SameAs(replacement),
                "TransformIdentity hook must be allowed to swap the projected identity.");
        }

        [Test]
        public void AuthenticatedWithoutBearerHeaderReturnsAnonymous()
        {
            // When no raw bearer token is recoverable, the provider
            // must not fall back to a UserName projection with an empty
            // password — same anti-pattern as
            // DefaultSessionlessIdentityProvider. It returns null (or
            // anonymous per options) so an upstream-authenticated
            // principal cannot impersonate a UserName account if the
            // server trusts upstream auth without re-verifying passwords.
            var provider = new JwtClaimSessionlessIdentityProvider();
            DefaultHttpContext context = BuildContext(
                bearer: null,
                claims: new Claim("sub", "alice"));

            IUserIdentity? identity = provider.Resolve(context);

            Assert.That(identity, Is.Null,
                "Default options (ReturnAnonymousForUnauthenticated = false) must " +
                "return null when no bearer is recoverable, NOT a UserName token " +
                "with an empty password. Upstream subject still available via " +
                "SecureChannelContext.UpstreamIdentity.");
        }

        private static DefaultHttpContext BuildContext(
            string? bearer,
            string? identityName = null,
            params Claim[] claims)
        {
            return BuildContext(bearer, identityName, (IEnumerable<Claim>)claims);
        }

        private static DefaultHttpContext BuildContext(
            string? bearer,
            string? identityName,
            IEnumerable<Claim> claims)
        {
            var identity = new ClaimsIdentity(
                claims,
                authenticationType: "JwtBearer",
                nameType: identityName != null ? ClaimTypes.Name : "name",
                roleType: ClaimTypes.Role);

            var context = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            };
            if (bearer != null)
            {
                context.Request.Headers.Authorization = "Bearer " + bearer;
            }
            return context;
        }
    }
}
