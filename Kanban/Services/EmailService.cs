using Azure;
using Azure.Communication.Email;
using Kanban.Models;
using Kanban.Repositories;
using Microsoft.Extensions.Caching.Memory;
using System.Net;

namespace Kanban.Services
{
    public class EmailService : IEmailService
    {
        private static readonly SemaphoreSlim DailyCounterLock = new(1, 1);
        private static readonly TimeSpan DefaultAttemptTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan InteractiveAttemptTimeout = TimeSpan.FromSeconds(15);

        private readonly EmailSettings? _emailSettings;
        private readonly EmailClient? _client;
        private readonly ILogger<EmailService> _logger;
        private readonly IMemoryCache _cache;
        private readonly IUserRepository _userRepository;
        private readonly TimeProvider _time;

        public EmailService(IConfiguration config, ILogger<EmailService> logger, IMemoryCache cache,
            IUserRepository userRepository, TimeProvider time)
        {
            _logger = logger;
            _cache = cache;
            _userRepository = userRepository;
            _time = time;
            _emailSettings = config.GetSection("EmailSettings").Get<EmailSettings>();

            if (_emailSettings == null
                || string.IsNullOrWhiteSpace(_emailSettings.ConnectionString)
                || string.IsNullOrWhiteSpace(_emailSettings.SenderEmail))
            {
                _logger.LogError("EmailSettings configuration is missing; Azure email sending is disabled.");
                return;
            }

            try
            {
                _client = new EmailClient(_emailSettings.ConnectionString);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An error occurred while initializing the Azure Email Client.");
            }
        }

        public async Task<bool> SendEmail(string to, string subject, string bodyHtml,
            int maxAttempts = 3, bool waitForDelivery = true, TimeSpan? attemptTimeout = null)
        {
            // A slow Azure endpoint must not hold the request (and the user's loading screen) open indefinitely.
            var perAttemptTimeout = attemptTimeout ?? DefaultAttemptTimeout;
            if (_client == null || _emailSettings == null)
            {
                _logger.LogWarning("Email could not be sent (Azure configuration is missing). Recipient: {To}", to);
                return false;
            }

            if (!await TryReserveDailySlot())
            {
                _logger.LogWarning("Daily email limit reached ({Limit}). Recipient: {To}", _emailSettings.DailyLimit, to);
                return false;
            }

            var emailMessage = new EmailMessage(
                senderAddress: _emailSettings.SenderEmail,
                recipientAddress: to,
                content: new EmailContent(subject)
                {
                    Html = bodyHtml
                }
            );

            var maxRetries = Math.Max(1, maxAttempts);
            for (int attempt = 0; attempt < maxRetries; attempt++)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(perAttemptTimeout);

                    var emailSendOperation = await _client.SendAsync(
                        waitForDelivery ? WaitUntil.Completed : WaitUntil.Started, emailMessage, timeout.Token);

                    if (waitForDelivery
                        && (!emailSendOperation.HasCompleted || emailSendOperation.Value.Status != EmailSendStatus.Succeeded))
                    {
                        throw new Exception($"Azure Email API Error. Status: {emailSendOperation.Value.Status}");
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    if (attempt < maxRetries - 1)
                    {
                        int delaySeconds = 2 * (attempt + 1);
                        _logger.LogWarning(ex, "Azure email sending failed, retrying ({Try}/{Max}). Recipient: {To}", attempt + 1, maxRetries, to);
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
                    }
                    else
                    {
                        _logger.LogError(ex, "Azure email sending failed after {Max} attempts. Recipient: {To}", maxRetries, to);
                    }
                }
            }
            return false;
        }

        public async Task<bool> SendVerificationCode(string to, string code)
        {
            string html = $@"
<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8'>
    <style>
        body {{
            font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif;
            background-color: #f4f7f6;
            margin: 0;
            padding: 0;
        }}
        .container {{
            max-width: 600px;
            margin: 40px auto;
            background-color: #ffffff;
            border-radius: 12px;
            box-shadow: 0 4px 12px rgba(0,0,0,0.05);
            overflow: hidden;
        }}
        .header {{
            background-color: #4F46E5;
            color: #ffffff;
            text-align: center;
            padding: 30px 20px;
        }}
        .header h1 {{
            margin: 0;
            font-size: 24px;
            font-weight: 600;
        }}
        .content {{
            padding: 40px 30px;
            color: #333333;
            line-height: 1.6;
        }}
        .content p {{
            margin: 0 0 20px 0;
            font-size: 16px;
        }}
        .code-container {{
            text-align: center;
            margin: 35px 0;
        }}
        .code {{
            display: inline-block;
            font-size: 36px;
            font-weight: 700;
            color: #4F46E5;
            background-color: #EEF2FF;
            padding: 15px 40px;
            border-radius: 8px;
            letter-spacing: 8px;
        }}
        .footer {{
            background-color: #f9fafb;
            text-align: center;
            padding: 20px;
            font-size: 13px;
            color: #9ca3af;
            border-top: 1px solid #e5e7eb;
        }}
    </style>
</head>
<body>
    <div class='container'>
        <div class='header'>
            <h1>Email Verification</h1>
        </div>
        <div class='content'>
            <p>Hello,</p>
            <p>Please use the following verification code to complete your account confirmation. For your security, do not share this code with anyone.</p>
            
            <div class='code-container'>
                <div class='code'>{code}</div>
            </div>
            
            <p>This code will expire shortly.</p>
            <p style='color: #6b7280; font-size: 14px;'>If you did not request this, you can safely ignore this email.</p>
        </div>
        <div class='footer'>
            &copy; {DateTime.Now.Year} Kanflow. All rights reserved.
        </div>
    </div>
</body>
</html>";

            return await SendEmail(to, "Account Verification Code", html,
                maxAttempts: 2, waitForDelivery: false, attemptTimeout: InteractiveAttemptTimeout);
        }

        // Sent instead of a code so sign-up doesn't reveal which emails are registered.
        public async Task<bool> SendAccountExists(string to)
        {
            string html = $@"
<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8'>
</head>
<body style=""font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif; background-color: #f4f7f6; margin: 0; padding: 0;"">
    <div style='max-width: 600px; margin: 40px auto; background-color: #ffffff; border-radius: 12px; box-shadow: 0 4px 12px rgba(0,0,0,0.05); overflow: hidden;'>
        <div style='background-color: #4F46E5; color: #ffffff; text-align: center; padding: 30px 20px;'>
            <h1 style='margin: 0; font-size: 24px; font-weight: 600;'>You already have an account</h1>
        </div>
        <div style='padding: 40px 30px; color: #333333; line-height: 1.6; font-size: 16px;'>
            <p style='margin: 0 0 20px 0;'>Hello,</p>
            <p style='margin: 0 0 20px 0;'>Someone tried to create a Kanflow account with this email address, but an account already exists.</p>
            <p style='margin: 0 0 20px 0;'>You can log in at <a href='https://{_emailSettings?.Domain}/' style='color: #4F46E5;'>{_emailSettings?.Domain}</a>. If you forgot your password, use &ldquo;Forgot password&rdquo; on the login screen.</p>
            <p style='margin: 0; color: #6b7280; font-size: 14px;'>If this wasn't you, you can safely ignore this email.</p>
        </div>
        <div style='background-color: #f9fafb; text-align: center; padding: 20px; font-size: 13px; color: #9ca3af; border-top: 1px solid #e5e7eb;'>
            &copy; {DateTime.Now.Year} Kanflow. All rights reserved.
        </div>
    </div>
</body>
</html>";

            return await SendEmail(to, "You already have a Kanflow account", html,
                maxAttempts: 2, waitForDelivery: false, attemptTimeout: InteractiveAttemptTimeout);
        }

        public async Task<bool> SendInvite(string to, string senderFullName, string senderEmail, string boardTitle, string token)
        {
            // User-supplied values; encode before placing them in the HTML body.
            var safeSenderName = WebUtility.HtmlEncode(senderFullName);
            var safeSenderEmail = WebUtility.HtmlEncode(senderEmail);
            var safeBoardTitle = WebUtility.HtmlEncode(boardTitle);
            var safeToken = Uri.EscapeDataString(token);

            string html = $@"
<!DOCTYPE html>
<html>
<head>
    <meta charset='utf-8'>
    <style>
        body {{
            font-family: 'Segoe UI', Tahoma, Geneva, Verdana, sans-serif;
            background-color: #f4f7f6;
            margin: 0;
            padding: 0;
        }}
        .container {{
            max-width: 600px;
            margin: 40px auto;
            background-color: #ffffff;
            border-radius: 12px;
            box-shadow: 0 4px 12px rgba(0,0,0,0.05);
            overflow: hidden;
        }}
        .header {{
            background-color: #4F46E5;
            color: #ffffff;
            text-align: center;
            padding: 30px 20px;
        }}
        .header h1 {{
            margin: 0;
            font-size: 24px;
            font-weight: 600;
        }}
        .content {{
            padding: 40px 30px;
            color: #333333;
            line-height: 1.6;
        }}
        .content p {{
            margin: 0 0 20px 0;
            font-size: 16px;
        }}
        .button-container {{
            text-align: center;
            margin: 35px 0;
        }}
        .btn {{
            display: inline-block;
            background-color: #4F46E5;
            color: #ffffff !important;
            text-decoration: none;
            padding: 14px 32px;
            border-radius: 8px;
            font-weight: 600;
            font-size: 16px;
            transition: background-color 0.3s;
        }}
        .btn:hover {{
            background-color: #4338ca;
        }}
        .footer {{
            background-color: #f9fafb;
            text-align: center;
            padding: 20px;
            font-size: 13px;
            color: #9ca3af;
            border-top: 1px solid #e5e7eb;
        }}
    </style>
</head>
<body>
    <div class='container'>
        <div class='header'>
            <h1>Board Invitation</h1>
        </div>
        <div class='content'>
            <p>Hello,</p>
            <p><b>{safeSenderName}</b> ({safeSenderEmail}) has invited you to collaborate on the board <b>""{safeBoardTitle}""</b>.</p>
            <p>Please log in to your Kanflow account to accept or decline this invitation.</p>
            
            <div class='button-container'>
                <a href='https://{_emailSettings?.Domain}/?token={safeToken}' class='btn'>Open Board</a>
            </div>
            
            <p style='color: #6b7280; font-size: 14px;'>If you did not expect this invitation, you can safely ignore this email.</p>
        </div>
        <div class='footer'>
            &copy; {DateTime.Now.Year} Kanflow. All rights reserved.
        </div>
    </div>
</body>
</html>";

            return await SendEmail(to, $"Invitation to collaborate on {boardTitle}", html,
                maxAttempts: 2, waitForDelivery: false, attemptTimeout: InteractiveAttemptTimeout);
        }

        private async Task<bool> TryReserveDailySlot()
        {
            var now = _time.GetLocalNow();
            var cacheKey = $"EmailCount_{now:yyyyMMdd}";
            var endOfDay = new DateTimeOffset(now.Date.AddDays(1), now.Offset);

            await DailyCounterLock.WaitAsync();
            try
            {
                // Seeded from the database so an app restart does not reset the day's count.
                if (!_cache.TryGetValue(cacheKey, out int currentCount))
                {
                    currentCount = await _userRepository.GetEmailCountToday();
                }

                if (currentCount >= _emailSettings?.DailyLimit)
                {
                    return false;
                }

                _cache.Set(cacheKey, currentCount + 1, endOfDay);
                return true;
            }
            finally
            {
                DailyCounterLock.Release();
            }
        }
    }
}