using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using PtixiakiReservations.Data;
using PtixiakiReservations.Models;
using PtixiakiReservations.Seeders;
using PtixiakiReservations.Services;

namespace PtixiakiReservations.Controllers
{
    // Handles user accounts, security, role management, and search sync
    public class ApplicationUserController : Controller
    {
        private readonly ApplicationDbContext _context;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly RoleManager<ApplicationRole> _roleManager;
        private readonly SignInManager<ApplicationUser> _signInManager;
        private readonly IEmailService _emailService;
        private readonly IMemoryCache _cache;
        private readonly IElasticSearch _elasticSearch;

        public ApplicationUserController(
            ApplicationDbContext context, 
            UserManager<ApplicationUser> userManager, 
            SignInManager<ApplicationUser> signInManager,
            RoleManager<ApplicationRole> roleManager, 
            IEmailService emailService,
            IMemoryCache cache,
            IElasticSearch elasticSearch)
        {
            _context = context;
            _userManager = userManager;
            _signInManager = signInManager;
            _roleManager = roleManager;
            _emailService = emailService;
            _cache = cache;
            _elasticSearch = elasticSearch;
        }

        // DTO for Elasticsearch organizer data
        public class OrganizerSearchDto
        {
            public string Id { get; set; }
            public string FirstName { get; set; }
            public string LastName { get; set; }
            public string Email { get; set; }
            public string UserName { get; set; }
        }

        // Syncs eligible organizers to Elasticsearch or removes them
        private async Task SyncOrRemoveUserFromElasticAsync(ApplicationUser user)
        {
            string indexName = "event_organizers";
            var allowedRoles = new[] { "Admin", "SuperOrganizer", "Event", "Venue", "Event Manager", "Venue Manager", "Super Organizer" };
            
            bool isOrganizer = false;
            foreach (var role in allowedRoles)
            {
                if (await _userManager.IsInRoleAsync(user, role))
                {
                    isOrganizer = true;
                    break;
                }
            }

            if (isOrganizer)
            {
                var dto = new OrganizerSearchDto
                {
                    Id = user.Id,
                    FirstName = user.FirstName ?? "",
                    LastName = user.LastName ?? "",
                    Email = user.Email ?? "",
                    UserName = user.UserName ?? ""
                };
                await _elasticSearch.CreateIndexIfNotExistsAsync(indexName);
                await _elasticSearch.AddOrUpdateAsync(dto, indexName);
            }
            else
            {
                await _elasticSearch.DeleteByIdAsync<OrganizerSearchDto>(user.Id, indexName);
            }
        }

        // Returns a paginated and searchable list of all users
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> Index(string searchQuery = null, int pageNumber = 1)
        {
            const int pageSize = 10; 

            var query = _context.Users.AsQueryable();

            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                var normalizedQuery = searchQuery.ToLower().Trim();
                query = query.Where(u => 
                    (u.Email != null && u.Email.ToLower().Contains(normalizedQuery)) ||
                    (u.FirstName != null && u.FirstName.ToLower().Contains(normalizedQuery)) ||
                    (u.LastName != null && u.LastName.ToLower().Contains(normalizedQuery)));
            }

            int totalItems = await query.CountAsync();
            int totalPages = totalItems > 0 ? (int)Math.Ceiling(totalItems / (double)pageSize) : 1;

            pageNumber = Math.Max(1, Math.Min(pageNumber, totalPages));

            var users = await query
                .OrderBy(u => u.Email) 
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(); 

            ViewBag.CurrentPage = pageNumber;
            ViewBag.TotalPages = totalPages;
            ViewBag.SearchQuery = searchQuery;
            ViewBag.TotalItems = totalItems;

            return View(users);
        }

        // Returns a paginated list of pending role elevation requests
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> RoleRequests(string searchQuery = null, int pageNumber = 1)
        {
            const int pageSize = 10; 

            var query = _context.Users.Where(u => 
                u.VenueManagerRequestStatus == "Pending" || 
                u.EventManagerRequestStatus == "Pending" || 
                u.SuperOrganizerRequestStatus == "Pending").AsQueryable();

            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                var normalizedQuery = searchQuery.ToLower().Trim();
                query = query.Where(u => 
                    (u.Email != null && u.Email.ToLower().Contains(normalizedQuery)) ||
                    (u.FirstName != null && u.FirstName.ToLower().Contains(normalizedQuery)) ||
                    (u.LastName != null && u.LastName.ToLower().Contains(normalizedQuery)));
            }

            int totalItems = await query.CountAsync();
            int totalPages = totalItems > 0 ? (int)Math.Ceiling(totalItems / (double)pageSize) : 1;
            pageNumber = Math.Max(1, Math.Min(pageNumber, totalPages));

            var pendingUsers = await query
                .OrderBy(u => u.Email) 
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(); 

            ViewBag.CurrentPage = pageNumber;
            ViewBag.TotalPages = totalPages;
            ViewBag.SearchQuery = searchQuery;
            ViewBag.TotalItems = totalItems;

            return View(pendingUsers);
        }

        // Approves role request, assigns role, and updates search index
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ApproveRoleRequest(string userId, string roleType)
        {
            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(roleType)) return BadRequest();

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null) return NotFound();

            string identityRoleTarget = "";

            switch (roleType)
            {
                case "VenueManager":
                    user.VenueManagerRequestStatus = "Approved";
                    identityRoleTarget = "Venue Manager"; 
                    break;
                case "Event":
                    user.EventManagerRequestStatus = "Approved";
                    identityRoleTarget = "Event Manager"; 
                    break;
                case "SuperOrganizer":
                    user.SuperOrganizerRequestStatus = "Approved";
                    identityRoleTarget = "Super Organizer";
                    break;
                default:
                    return BadRequest("Invalid role type requested.");
            }

            if (!string.IsNullOrEmpty(identityRoleTarget))
            {
                if (!await _roleManager.RoleExistsAsync(identityRoleTarget))
                {
                    await _roleManager.CreateAsync(new ApplicationRole { Name = identityRoleTarget });
                }

                if (!await _userManager.IsInRoleAsync(user, identityRoleTarget))
                {
                    await _userManager.AddToRoleAsync(user, identityRoleTarget);
                }
            }

            await _userManager.UpdateAsync(user);
            await SyncOrRemoveUserFromElasticAsync(user);

            return RedirectToAction(nameof(RoleRequests));
        }

        // Rejects role request and updates search index
        [HttpPost]
        [ValidateAntiForgeryToken]
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> RejectRoleRequest(string userId, string roleType)
        {
            if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(roleType)) return BadRequest();

            var user = await _userManager.FindByIdAsync(userId);
            if (user == null) return NotFound();

            switch (roleType)
            {
                case "VenueManager":
                    user.VenueManagerRequestStatus = "Rejected";
                    break;
                case "Event":
                    user.EventManagerRequestStatus = "Rejected";
                    break;
                case "SuperOrganizer":
                    user.SuperOrganizerRequestStatus = "Rejected";
                    break;
            }

            await _userManager.UpdateAsync(user);
            await SyncOrRemoveUserFromElasticAsync(user);

            return RedirectToAction(nameof(RoleRequests));
        }

        // Returns user profile details
        public async Task<IActionResult> Details(string id)
        {
            if (string.IsNullOrEmpty(id)) return NotFound();

            var user = await _context.Users.FirstOrDefaultAsync(m => m.Id == id);
            if (user == null) return NotFound();

            return View(user);
        }

        // Renders role modification view
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ChangeRole(string id)
        {
            var user = await _userManager.FindByIdAsync(id);
            if (user == null) return NotFound();

            return View(user);
        }

        // Updates user role and synchronizes search index
        [Authorize(Roles = "Admin")]
        public async Task<IActionResult> ChangeRoleAction(string id, string Role)
        {
            var user = await _userManager.FindByIdAsync(id);
            if (user == null) return NotFound();

            bool alreadyHasRole = await _userManager.IsInRoleAsync(user, Role);

            var currentRoles = await _userManager.GetRolesAsync(user);
            if (currentRoles.Any())
            {
                var removeResult = await _userManager.RemoveFromRolesAsync(user, currentRoles);
                if (!removeResult.Succeeded) return BadRequest("Failed to remove existing roles.");
            }

            string roleToAssign = alreadyHasRole ? "User" : Role;

            var addResult = await _userManager.AddToRoleAsync(user, roleToAssign);
            if (!addResult.Succeeded) return BadRequest($"Failed to assign the {roleToAssign} role.");

            await _context.SaveChangesAsync();
            await SyncOrRemoveUserFromElasticAsync(user);

            return RedirectToAction("Index", "ApplicationUser");
        }

        // Seeds default administrative users and roles
        public async Task<IActionResult> SeedAdminUser()
        {
            try
            {
                await ApplicationDbSeed.SeedAsync(_userManager, _roleManager);
                return Ok("Admin seeding completed successfully.");
            }
            catch (Exception ex)
            {
                return BadRequest($"Seeding failed: {ex.Message}");
            }
        }

        // Returns city autocomplete suggestions as JSON
        [HttpGet]
        public JsonResult SearchCities(string term)
        {
            var cities = _context.City
                .Where(c => c.Name.Contains(term))
                .Select(c => new { id = c.Id, value = c.Name })
                .Take(10)
                .ToList();

            return Json(cities);
        }

        // DTO for 2FA toggle
        public class Toggle2FaRequest
        {
            public string Password { get; set; }
            public bool Enable { get; set; } 
        }

        // Toggles two-factor authentication status
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Toggle2Fa([FromBody] Toggle2FaRequest request)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Unauthorized();

            var isPasswordValid = await _userManager.CheckPasswordAsync(user, request.Password);
            if (!isPasswordValid) return BadRequest(new { message = "Incorrect password." });

            var result = await _userManager.SetTwoFactorEnabledAsync(user, request.Enable);
            if (result.Succeeded)
            {
                await _signInManager.RefreshSignInAsync(user);
                return Ok(new { message = request.Enable ? "2FA Enabled" : "2FA Disabled" });
            }

            return BadRequest(new { message = "Failed to update settings." });
        }

        // Generates and emails a verification code
        [HttpPost]
        public async Task<IActionResult> GenerateEmailConfirmationCode()
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return NotFound(new { message = "User not found." });
            if (string.IsNullOrWhiteSpace(user.Email)) return BadRequest(new { message = "No email address is set on this account." });

            string code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            var cacheKey = $"EmailConfirm_{user.Id}";
            _cache.Set(cacheKey, code, TimeSpan.FromMinutes(10));

            string subject = "Your EventSphere Security Code";
            string message = $@"
                <div style='font-family: Arial, sans-serif; padding: 20px; color: #333;'>
                    <h2>Security Verification</h2>
                    <p>You requested a verification code.</p>
                    <p>Your code is: <strong style='font-size: 24px; color: #4F46E5;'>{code}</strong></p>
                    <p style='font-size: 12px; color: #666;'>If you did not request this code, please ignore this email.</p>
                </div>";

            try
            {
                await _emailService.SendEmailAsync(user.Email, subject, message);
                return Ok();
            }
            catch (Exception ex)
            {
                _cache.Remove(cacheKey);
                Console.WriteLine($"EMAIL ERROR: {ex}");
                return StatusCode(500, new { message = $"Failed to send verification email: {ex.Message}" });
            }
        }

        // Validates confirmation code and marks email as confirmed
        [HttpPost]
        public async Task<IActionResult> ConfirmEmailCode(string code)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return NotFound();

            var cacheKey = $"EmailConfirm_{user.Id}";
            if (_cache.TryGetValue(cacheKey, out string expectedCode) && code?.Trim() == expectedCode)
            {
                _cache.Remove(cacheKey);
                user.EmailConfirmed = true;
                await _userManager.UpdateAsync(user);
                return Ok(new { success = true });
            }

            return BadRequest("Invalid code.");
        }

        // DTOs for email change workflow
        public class EmailChangeRequestDto
        {
            public string NewEmail { get; set; }
        }

        public class ConfirmEmailChangeDto
        {
            public string Code { get; set; }
            public string NewEmail { get; set; }
        }

        // Verifies ownership of current email via 2FA token
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyCurrentEmailOwnership(string code)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Unauthorized();

            var cacheKey = $"EmailConfirm_{user.Id}";
            if (!_cache.TryGetValue(cacheKey, out string expectedCode) || code?.Trim() != expectedCode)
                return BadRequest(new { message = "Invalid or expired code." });

            _cache.Remove(cacheKey);
            return Ok();
        }

        // Generates and emails an OTP for email change
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> GenerateEmailChangeCode([FromBody] EmailChangeRequestDto request)
        {
            var newEmail = request?.NewEmail?.Trim();
            if (string.IsNullOrWhiteSpace(newEmail))
                return BadRequest(new { message = "Please enter a valid email address." });

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Unauthorized();

            var existingUser = await _userManager.FindByEmailAsync(newEmail);
            if (existingUser != null && existingUser.Id != user.Id)
            {
                return BadRequest(new { message = "This email address is already in use." });
            }

            string otpCode = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000).ToString();

            var cacheKey = $"EmailChange_{user.Id}_{newEmail.ToLower()}";
            _cache.Set(cacheKey, otpCode, TimeSpan.FromMinutes(10));

            string subject = "Verify your new email address";
            string message = $@"
                <div style='font-family: Arial, sans-serif; padding: 20px; color: #333;'>
                    <h2>Email Change Request</h2>
                    <p>Your verification code to change your email is: <strong style='font-size: 24px; color: #4F46E5;'>{otpCode}</strong></p>
                    <p style='font-size: 12px; color: #666;'>This code expires in 10 minutes.</p>
                </div>";

            try
            {
                await _emailService.SendEmailAsync(newEmail, subject, message);
                return Ok();
            }
            catch (Exception ex)
            {
                _cache.Remove(cacheKey);
                Console.WriteLine($"EMAIL ERROR: {ex}");
                return StatusCode(500, new { message = $"Failed to send verification email: {ex.Message}" });
            }
        }

        // Validates OTP, updates email, and synchronizes search index
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ConfirmEmailChangeCode([FromBody] ConfirmEmailChangeDto request)
        {
            var cleanCode = request?.Code?.Trim();
            var cleanEmail = request?.NewEmail?.Trim();

            if (string.IsNullOrWhiteSpace(cleanCode) || string.IsNullOrWhiteSpace(cleanEmail))
                return BadRequest();

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Unauthorized();

            var cacheKey = $"EmailChange_{user.Id}_{cleanEmail.ToLower()}";
            if (!_cache.TryGetValue(cacheKey, out string expectedCode))
            {
                return BadRequest(new { message = "Code has expired. Please request a new one." });
            }

            if (cleanCode != expectedCode)
            {
                return BadRequest(new { message = "Invalid verification code." });
            }

            _cache.Remove(cacheKey);

            user.Email = cleanEmail;
            user.EmailConfirmed = true;
            user.UserName = cleanEmail;

            var result = await _userManager.UpdateAsync(user);

            if (result.Succeeded)
            {
                await SyncOrRemoveUserFromElasticAsync(user);
                return Ok();
            }

            return BadRequest(new { message = "Failed to update email in the database." });
        }

        // DTO for password change
        public class ChangePasswordDto
        {
            public string CurrentPassword { get; set; }
            public string NewPassword { get; set; }
            public string ConfirmPassword { get; set; }
        }

        // Updates account password and sends notification email
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordDto request)
        {
            if (request.NewPassword != request.ConfirmPassword)
                return BadRequest(new { message = "New passwords do not match." });

            var user = await _userManager.GetUserAsync(User);
            if (user == null) return Unauthorized();

            var result = await _userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);

            if (result.Succeeded)
            {
                await _signInManager.RefreshSignInAsync(user);

                string subject = "Your password has been changed";
                string message = $@"
                    <div style='font-family: Arial, sans-serif; padding: 20px; color: #333;'>
                        <h2 style='color: #4F46E5;'>Password Changed</h2>
                        <p>Hello,</p>
                        <p>The password for your EventSphere account was recently changed.</p>
                        <p>If you made this change, you can safely ignore this email.</p>
                        <p style='color: #DC2626; font-weight: bold;'>If you did not make this change, please contact support immediately!</p>
                    </div>";

                try
                {
                    await _emailService.SendEmailAsync(user.Email, subject, message);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"EMAIL ERROR: {ex}");
                }

                return Ok();
            }

            return BadRequest(new { message = string.Join(" ", result.Errors.Select(e => e.Description)) });
        }
    }
}