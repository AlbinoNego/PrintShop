using Microsoft.AspNetCore.Mvc;
using PrintShop.Services;

namespace PrintShop.Controllers;

public class HomeController : Controller
{
    // Os precos da tela inicial sao os mesmos configurados pelo admin.
    public IActionResult Index(
        [FromServices] AdminSettingsService settings,
        [FromServices] PrinterRegistryService printers)
    {
        // Colorido so e anunciado quando ha uma impressora colorida cadastrada.
        ViewBag.HasColor = printers.GetPrinters().Any(printer => printer.SupportsColor);
        return View(settings.Get());
    }

    // Destino do UseExceptionHandler em producao: nunca mostra detalhes do erro ao cliente.
    [IgnoreAntiforgeryToken]
    public IActionResult Error()
    {
        Response.StatusCode = StatusCodes.Status500InternalServerError;
        return View("Error", 500);
    }

    // Destino do UseStatusCodePagesWithReExecute para 404, 403 e afins.
    [IgnoreAntiforgeryToken]
    // O codigo chega como {id} pela rota padrao (/Home/Status/404). FromRoute porque a
    // reexecucao repete o formulario original, que pode ter um campo "id" proprio.
    public IActionResult Status([FromRoute] int id)
    {
        Response.StatusCode = id is >= 400 and <= 599 ? id : StatusCodes.Status404NotFound;
        return View("Error", Response.StatusCode);
    }
}
