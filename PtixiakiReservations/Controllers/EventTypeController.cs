using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PtixiakiReservations.Data;
using PtixiakiReservations.Models;
using PtixiakiReservations.Services;

namespace PtixiakiReservations.Controllers
{
    // Handles management of global event categories
    public class EventTypeController : Controller
    {       
        private readonly ApplicationDbContext _context;
        private readonly IImageStorageService _imageStorage;
        private readonly ILogger<EventTypeController> _logger;

        public EventTypeController(
            IImageStorageService imageStorage, 
            ILogger<EventTypeController> logger, 
            ApplicationDbContext context)
        {
            _imageStorage = imageStorage;
            _logger = logger;
            _context = context;
        }

        // Returns a paginated and searchable list of event types
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ManageEventType(string searchQuery = null, int pageNumber = 1)
        {
            const int pageSize = 10; 
            var query = _context.EventType.AsQueryable();

            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                var normalizedQuery = searchQuery.ToLower().Trim();
                query = query.Where(et => et.Name.ToLower().Contains(normalizedQuery));
            }

            int totalItems = await query.CountAsync();
            int totalPages = totalItems > 0 ? (int)Math.Ceiling(totalItems / (double)pageSize) : 1;
            pageNumber = Math.Max(1, Math.Min(pageNumber, totalPages));

            var eventTypes = await query
                .OrderBy(et => et.Name) 
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            ViewBag.CurrentPage = pageNumber;
            ViewBag.TotalPages = totalPages;
            ViewBag.SearchQuery = searchQuery;
            ViewBag.TotalItems = totalItems;

            return View(eventTypes);
        }

        // Renders the event type creation form
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public IActionResult CreateEventType()
        {
            return View();
        }

        // Creates a new event type and processes its thumbnail image upload
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> CreateEventType(string ETName, IFormFile? imageFile)
        {
            if (string.IsNullOrWhiteSpace(ETName))
            {
                ModelState.AddModelError("ETName", "Event Type Name is required.");
                return View();
            }

            string imagePath = null;
            
            if (imageFile != null && imageFile.Length > 0)
            {
                try
                {
                    imagePath = await _imageStorage.SaveOriginalAsync(imageFile, "eventTypes");
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error saving event type image to disk.");
                    return BadRequest(new { success = false, message = "Error saving image." });
                }
            }
            
            _context.EventType.Add(new EventType { Name = ETName.Trim(), ImagePath = imagePath });
            await _context.SaveChangesAsync();
            
            return RedirectToAction(nameof(ManageEventType));
        }

        // Cascades the deletion of a category and its associated events, reservations, venue links, and images
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> DeleteEventType(int id)
        {
            var et = await _context.EventType.FindAsync(id);
            if (et == null) return RedirectToAction(nameof(ManageEventType));

            try
            {
                var masterEventIds = await _context.Event.Where(e => e.EventTypeId == id).Select(e => e.Id).ToListAsync();
                var childEventIds = await _context.Event.Where(e => e.ParentEventId.HasValue && masterEventIds.Contains(e.ParentEventId.Value)).Select(e => e.Id).ToListAsync();
                var allEventIds = masterEventIds.Concat(childEventIds).Distinct().ToList();

                var eventImagePaths = await _context.Event.Where(e => allEventIds.Contains(e.Id)).Select(e => e.ImagePath).ToListAsync();
                var galleryImagePaths = await _context.Event.Where(e => allEventIds.Contains(e.Id)).SelectMany(e => e.GalleryImages).Select(g => g.ImagePath).ToListAsync();

                await _context.VenueCategory.Where(vc => vc.CategoryId == id).ExecuteDeleteAsync();

                if (allEventIds.Any())
                {
                    await _context.Set<Wishlist>().Where(w => allEventIds.Contains(w.EventId)).ExecuteDeleteAsync();

                    await _context.Reservation.Where(r => allEventIds.Contains(r.EventId)).ExecuteDeleteAsync();
                    await _context.Event.Where(e => allEventIds.Contains(e.Id)).SelectMany(e => e.GalleryImages).ExecuteDeleteAsync();

                    if (childEventIds.Any())
                        await _context.Event.Where(e => childEventIds.Contains(e.Id)).ExecuteDeleteAsync();
                    
                    if (masterEventIds.Any())
                        await _context.Event.Where(e => masterEventIds.Contains(e.Id)).ExecuteDeleteAsync();
                }

                var allPathsToDelete = eventImagePaths.Concat(galleryImagePaths)
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Distinct()
                    .ToList();

                foreach (var path in allPathsToDelete)
                {
                    bool stillUsed = await _context.Event.AnyAsync(e => e.ImagePath == path)
                        || await _context.Set<EventImage>().AnyAsync(g => g.ImagePath == path);
                    if (!stillUsed) _imageStorage.DeleteUploadedFile(path);
                }

                if (!string.IsNullOrEmpty(et.ImagePath))
                {
                    _imageStorage.DeleteUploadedFile(et.ImagePath);
                }

                _context.EventType.Remove(et);
                await _context.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to execute cascading deletion for Event Type ID {Id}", id);
                TempData["ErrorMessage"] = "Could not delete category due to database constraints.";
            }
            
            return RedirectToAction(nameof(ManageEventType));
        }

        // Renders the event type edit form
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> EditEventType(int ETId)
        {
            var et = await _context.EventType.FindAsync(ETId);
            if (et == null) return NotFound();
            return View(et);
        }

        // Updates the event type name and optionally replaces its thumbnail image
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> EditEventType(int ETId, string ETName, IFormFile? imageFile)
        {
            var et = await _context.EventType.FindAsync(ETId);

            if (et != null)
            {
                if (string.IsNullOrWhiteSpace(ETName))
                {
                    ModelState.AddModelError("ETName", "Event Type Name is required.");
                    return View(et); 
                }
                et.Name = ETName.Trim();
                
                if (imageFile != null && imageFile.Length > 0)
                {
                    try
                    {
                        var oldPath = et.ImagePath;
                        var newPath = await _imageStorage.SaveOriginalAsync(imageFile, "eventTypes");

                        if (!string.IsNullOrEmpty(oldPath))
                        {
                            _imageStorage.DeleteUploadedFile(oldPath);
                        }

                        et.ImagePath = newPath;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error saving event type image to disk.");
                        return BadRequest(new { success = false, message = "Error saving image." });
                    }
                }
            
                _context.Update(et);
                await _context.SaveChangesAsync();
                
                return RedirectToAction(nameof(ManageEventType));
            }
            return NoContent();
        }

        // Retrieves all categories as JSON for public API consumption
        [HttpGet]
        [AllowAnonymous] 
        public async Task<IActionResult> GetCategories()
        {
            var categories = await _context.EventType
                .Select(c => new { id = c.Id, name = c.Name, imagePath = c.ImagePath })
                .ToListAsync();

            return Json(categories);
        }
    }
}