using CoppAddresd.Auth.Controllers;
using Microsoft.AspNetCore.Mvc.ApplicationModels;

namespace CoppAddresd.Auth.Configuration;

/// <summary>Retira las rutas de acceso heredadas del mapa HTTP y de OpenAPI.</summary>
public sealed class LegacyPatientIdentityConvention(bool enabled) : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        if (enabled)
            return;

        foreach (var controller in application.Controllers.Where(c => c.ControllerType.AsType() == typeof(AuthController)))
        {
            for (var i = controller.Actions.Count - 1; i >= 0; i--)
            {
                if (controller.Actions[i].ActionMethod.Name is
                    nameof(AuthController.IdLookup) or
                    nameof(AuthController.SendOtp) or
                    nameof(AuthController.VerifyOtp) or
                    nameof(AuthController.SendRecoveryCode) or
                    nameof(AuthController.RecoverPassword) or
                    nameof(AuthController.SetFirstPassword))
                {
                    controller.Actions.RemoveAt(i);
                }
            }
        }
    }
}
