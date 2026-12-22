using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Formats.Cbor;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using VirtoCommerce.Passkeys.Core.Models;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Security;
using VirtoCommerce.Platform.Core.Security.SignInMethods;
using VirtoCommerce.Platform.Security.SignInMethods;
using static VirtoCommerce.Passkeys.Core.ModuleConstants.Security;

namespace VirtoCommerce.Passkeys.Data.Services;

public class PasskeySignInMethodProvider(
    IOptions<PasskeyOptions> passkeyOptions,
    UserManager<ApplicationUser> userManager)
    : ISignInMethodProvider
{
    public virtual async Task<IList<SignInMethod>> GetSignInMethodsAsync(ApplicationUser user = null)
    {
        if (!passkeyOptions.Value.Enabled)
        {
            return [];
        }

        var signInMethod = AbstractTypeFactory<SignInMethod>.TryCreateInstance();

        signInMethod.Kind = SignInType;
        signInMethod.Name = SignInType;
        signInMethod.DisplayName = SignInType;
        signInMethod.CanCreateKey = true;
        signInMethod.CanRenameKey = true;
        signInMethod.CanDeleteKey = true;

        if (user != null)
        {
            var passkeys = await userManager.GetPasskeysAsync(user);
            var keys = new List<SignInKey>(passkeys.Count);

            foreach (var passkey in passkeys)
            {
                keys.Add(BuildSignInKey(await GetPasskeyToNameAsync(user, passkey)));
            }

            signInMethod.Keys = keys;
        }

        return [signInMethod];
    }

    // The passkey list omits the attestation object, so an unnamed key is read in full to name it by its authenticator
    private async Task<UserPasskeyInfo> GetPasskeyToNameAsync(ApplicationUser user, UserPasskeyInfo passkey)
    {
        if (!string.IsNullOrWhiteSpace(passkey.Name))
        {
            return passkey;
        }

        return await userManager.GetPasskeyAsync(user, passkey.CredentialId) ?? passkey;
    }

    public virtual async Task<IdentityResult> RenameKeyAsync(ApplicationUser user, string signInMethodName, string keyId, string name)
    {
        var passkey = await userManager.GetPasskeyAsync(user, Base64Url.DecodeFromChars(keyId));

        if (passkey is null)
        {
            return IdentityResult.Failed(SignInMethodErrorDescriber.SignInKeyNotFound());
        }

        passkey.Name = name.WhiteSpaceToNull();

        return await userManager.AddOrUpdatePasskeyAsync(user, passkey);
    }

    public virtual Task<IdentityResult> DeleteKeyAsync(ApplicationUser user, string signInMethodName, string keyId)
    {
        return userManager.RemovePasskeyAsync(user, Base64Url.DecodeFromChars(keyId));
    }

    protected virtual SignInKey BuildSignInKey(UserPasskeyInfo passkey)
    {
        var key = AbstractTypeFactory<SignInKey>.TryCreateInstance();

        key.Id = Base64Url.EncodeToString(passkey.CredentialId);
        key.Name = GetKeyName(passkey);
        key.CreatedDate = passkey.CreatedAt.UtcDateTime;
        key.State = GetKeyState(passkey);

        return key;
    }

    protected virtual string GetKeyName(UserPasskeyInfo passkey)
    {
        if (!string.IsNullOrWhiteSpace(passkey.Name))
        {
            return passkey.Name;
        }

        var aaguid = ReadAaguid(GetAttestationObject(passkey));

        return KnownAuthenticators.GetName(aaguid);
    }

    private static byte[] GetAttestationObject(UserPasskeyInfo passkey)
    {
        try
        {
            return passkey.AttestationObject;
        }
        catch (InvalidOperationException)
        {
            // Identity throws when the passkey was read without its attestation object
            return [];
        }
    }

    private static Guid? ReadAaguid(byte[] attestationObject)
    {
        if (attestationObject is null || attestationObject.Length == 0)
        {
            return null;
        }

        // rpIdHash + flags + signCount precede the AAGUID in authenticator data
        const int aaguidOffset = 32 + 1 + 4;
        const int aaguidLength = 16;

        var reader = new CborReader(attestationObject, CborConformanceMode.Lax);
        reader.ReadStartMap();

        while (reader.PeekState() != CborReaderState.EndMap)
        {
            if (reader.ReadTextString() != "authData")
            {
                reader.SkipValue();
                continue;
            }

            var authData = reader.ReadByteString();

            return authData.Length >= aaguidOffset + aaguidLength
                ? new Guid(authData.AsSpan(aaguidOffset, aaguidLength), bigEndian: true)
                : null;
        }

        return null;
    }

    protected virtual string GetKeyState(UserPasskeyInfo passkey)
    {
        if (!passkey.IsBackupEligible)
        {
            return KeyState.DeviceOnly;
        }

        return passkey.IsBackedUp
            ? KeyState.BackedUp
            : KeyState.NotBackedUp;
    }
}
