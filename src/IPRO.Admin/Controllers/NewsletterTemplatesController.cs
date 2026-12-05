using System.Security.Claims;
using IPRO.Admin.Infrastructure;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IPRO.Admin.Controllers;

[Authorize(Policy = "SuperAdmin")]
public class NewsletterTemplatesController : Controller
{
    private readonly IUnitOfWork _uow;
    private readonly IAdminAuditLogService _auditLog;

    public NewsletterTemplatesController(IUnitOfWork uow, IAdminAuditLogService auditLog)
    {
        _uow = uow;
        _auditLog = auditLog;
    }

    private int CurrentAdminId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "0");
    private string CurrentAdminUsername => User.Identity?.Name ?? "unknown";

    public async Task<IActionResult> Index()
    {
        var templates = await _uow.NewsLetterTemplates.GetAllAsync();
        return View(templates.OrderBy(t => t.SortOrder).ThenBy(t => t.Name));
    }

    public IActionResult Create()
    {
        return View("Edit", new NewsLetterTemplate { IsActive = true });
    }

    public async Task<IActionResult> Edit(int id)
    {
        var template = await _uow.NewsLetterTemplates.GetByIdAsync(id);
        if (template == null) return NotFound();
        return View(template);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(NewsLetterTemplate model)
    {
        model.Name = model.Name?.Trim() ?? string.Empty;
        model.Description = model.Description?.Trim() ?? string.Empty;
        model.Subject = model.Subject?.Trim() ?? string.Empty;
        model.HtmlBody = HtmlContentSanitizer.Sanitize(model.HtmlBody?.Trim());
        model.TextBody = model.TextBody?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(model.Name))
        {
            ModelState.AddModelError(nameof(model.Name), "Template name is required.");
        }

        if (string.IsNullOrWhiteSpace(model.Subject))
        {
            ModelState.AddModelError(nameof(model.Subject), "Subject line is required.");
        }

        if (string.IsNullOrWhiteSpace(model.HtmlBody) && string.IsNullOrWhiteSpace(model.TextBody))
        {
            ModelState.AddModelError(nameof(model.HtmlBody), "Provide either an HTML body or a plain text body.");
        }

        // 683 (audit 2026-11-26, A03-15): a value longer than its column failed the save with an error page; the
        // form now says which field is too long (shown in the form's summary, which lists form-wide messages).
        foreach (var problem in ContentFieldLimits.Problems(
                     ("Template name", model.Name, 160), ("Description", model.Description, 500), ("Subject line", model.Subject, 200)))
            ModelState.AddModelError(string.Empty, problem);

        if (!ModelState.IsValid)
        {
            return View(model);
        }

        var isNew = model.Id == 0;
        if (isNew)
        {
            // 631: the new template is the fields the form shows, nothing else the request names.
            await _uow.NewsLetterTemplates.AddAsync(new NewsLetterTemplate
            {
                Name = model.Name,
                Description = model.Description,
                Subject = model.Subject,
                HtmlBody = model.HtmlBody,
                TextBody = model.TextBody,
                IsActive = model.IsActive,
                SortOrder = model.SortOrder,
                CreatedAt = DateTime.UtcNow
            });
        }
        else
        {
            var existing = await _uow.NewsLetterTemplates.GetByIdAsync(model.Id);
            if (existing == null) return NotFound();

            existing.Name = model.Name;
            existing.Description = model.Description;
            existing.Subject = model.Subject;
            existing.HtmlBody = model.HtmlBody;
            existing.TextBody = model.TextBody;
            existing.IsActive = model.IsActive;
            existing.SortOrder = model.SortOrder;
            _uow.NewsLetterTemplates.Update(existing);
        }

        await _uow.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, isNew ? "NewsletterTemplateCreate" : "NewsletterTemplateEdit", $"Newsletter template '{model.Name}' {(isNew ? "created" : "updated")}");
        TempData["Success"] = "Newsletter template saved.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Deactivate(int id)
    {
        var template = await _uow.NewsLetterTemplates.GetByIdAsync(id);
        if (template == null) return NotFound();
        template.IsActive = false;
        _uow.NewsLetterTemplates.Update(template);
        await _uow.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "NewsletterTemplateDeactivate", $"Newsletter template '{template.Name}' deactivated");
        TempData["Success"] = $"{template.Name} is no longer offered to agents.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Restore(int id)
    {
        var template = await _uow.NewsLetterTemplates.GetByIdAsync(id);
        if (template == null) return NotFound();
        template.IsActive = true;
        _uow.NewsLetterTemplates.Update(template);
        await _uow.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "NewsletterTemplateRestore", $"Newsletter template '{template.Name}' restored");
        TempData["Success"] = $"{template.Name} is available to agents again.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var template = await _uow.NewsLetterTemplates.GetByIdAsync(id);
        if (template == null) return NotFound();
        _uow.NewsLetterTemplates.Remove(template);
        await _uow.SaveChangesAsync();
        await _auditLog.LogAsync(CurrentAdminId, CurrentAdminUsername, "NewsletterTemplateDelete", $"Newsletter template '{template.Name}' permanently deleted");
        TempData["Success"] = $"{template.Name} was deleted.";
        return RedirectToAction(nameof(Index));
    }
}
