using SteamKit2.Authentication;
using SteamKit2.Internal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static SteamKit2.Internal.CMsgRemoteClientBroadcastStatus;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.StartPanel;

namespace ChatLogger
{
    public class DeviceAuth : IAuthenticator
    {

        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
        {
            return AskForCode("Phone", previousCodeWasIncorrect);
        }

        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
        {
            return AskForCode("Email", previousCodeWasIncorrect);
        }

        private static Task<string> AskForCode(string type, bool previousCodeWasIncorrect)
        {
            using (var dialog = new SteamGuard(type, HandleLogin.CurrentUsername, previousCodeWasIncorrect))
            {
                dialog.ShowDialog();
            }

            if (SteamGuard.AuthCode.Length != 5)
            {
                throw new OperationCanceledException("Steam Guard was cancelled.");
            }

            return Task.FromResult(SteamGuard.AuthCode);
        }

        public Task<bool> AcceptDeviceConfirmationAsync()
        {
            //InfoForm.InfoHelper.CustomMessageBox.Show("🔒 Steam Guard", "Please accept the device confirmation request on Steam Mobile App.");

            return Task.FromResult(false);//false to force 2fa code
        }

        public EAuthSessionGuardType NeedGuardType()
        {
            return EAuthSessionGuardType.k_EAuthSessionGuardType_DeviceConfirmation;
        }
    }
}