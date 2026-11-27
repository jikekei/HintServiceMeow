namespace HintServiceMeow.Core.Utilities.UnityAdaptors
{
    using System;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Models.Arguments;
    using HintServiceMeow.Core.Utilities.Tools;
    using Mirror;

    internal class ScpslDisplayOutput(NetworkConnection connectionToPlayer) : IDisplayOutput
    {
        private static readonly Hints.HintParameter[] DefaultParameters = [new Hints.StringHintParameter(string.Empty)];
        private static readonly Hints.HintEffect[] DefaultEffects = [new Hints.AlphaEffect(1)];

        private readonly NetworkConnection? connectionToPlayer = connectionToPlayer;

        public void ShowHint(DisplayOutputArg ev)
        {
            try
            {
                if (connectionToPlayer is not { isReady: true })
                    return;

                Hints.HintMessage hintMessageTemplate = new(new Hints.TextHint(ev.Content, DefaultParameters, DefaultEffects, 99999f));
                connectionToPlayer.Send(hintMessageTemplate);
            }
            catch (Exception ex)
            {
                Logger.Instance.Error(ex);
            }
        }
    }
}
