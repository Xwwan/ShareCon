# Security / 安全报告

Please do not open a public issue for vulnerabilities or disclose pairing
secrets. Use GitHub's **Report a vulnerability** private advisory for
`Xwwan/ShareCon`. If that feature is unavailable, contact the repository owner
privately through GitHub before disclosing details. Include affected version,
reproduction steps, and impact. No response time or bounty is promised.

请勿公开漏洞细节或配对密钥。优先使用 GitHub 仓库的私密漏洞报告功能。

ShareCon is intended for trusted local networks. Device discovery is an
unauthenticated address hint. Pairing and transport use project-specific
cryptographic code that has not had an independent audit. Keep TCP 43822 and
UDP 43823 on trusted private networks only.
