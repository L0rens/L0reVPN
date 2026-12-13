#include <QCoreApplication>
#include <QFile>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLocalSocket>
#include <sys/socket.h>
#include "daemonlocalserverconnection.h"
#include <QSocketNotifier>
#include <csignal>
#include <sys/signalfd.h>
#include "daemonlocalserver.h"
#include "killswitch.h"
#include "linuxdaemon.h"

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    if (app.arguments().contains("--check-config")) {
        QFile input;
        if (!input.open(stdin, QIODevice::ReadOnly)) return 1;
        InterfaceConfig cfg;
        auto obj = QJsonDocument::fromJson(input.readLine(8192)).object();
        if (!Daemon::parseConfig(obj, cfg)) return 1;
        QJsonObject result {
            { "address", cfg.m_deviceIpv4Address }, { "dns", cfg.m_primaryDnsServer },
            { "port", cfg.m_serverPort }, { "H4", cfg.m_transportPacketMagicHeader },
            { "killSwitch", cfg.m_killSwitchEnabled }, { "routes", cfg.m_allowedIPAddressRanges.size() }
        };
        puts(QJsonDocument(result).toJson(QJsonDocument::Compact).constData());
        return 0;
    }
    if (app.arguments().contains("--self-test")) {
        LinuxDaemon daemon;
        int pair[2];
        if (socketpair(AF_UNIX, SOCK_STREAM, 0, pair) != 0) return 1;
        QLocalSocket service, client;
        if (!service.setSocketDescriptor(pair[0]) || !client.setSocketDescriptor(pair[1])) return 1;
        DaemonLocalServerConnection session(nullptr, &service);
        QObject::connect(&client, &QLocalSocket::readyRead, [&]() {
            if (!client.canReadLine()) return;
            auto reply = QJsonDocument::fromJson(client.readLine()).object();
            app.exit(reply.value("type") == "status" && reply.value("connected") == false ? 0 : 1);
        });
        QTimer::singleShot(2000, &app, [&]() { app.exit(1); });
        client.write("{\"type\":\"status\"}\n");
        return app.exec();
    }
    sigset_t mask;
    sigemptyset(&mask);
    sigaddset(&mask, SIGTERM);
    sigaddset(&mask, SIGINT);
    if (sigprocmask(SIG_BLOCK, &mask, nullptr) != 0) return 1;
    const int fd = signalfd(-1, &mask, SFD_CLOEXEC | SFD_NONBLOCK);
    if (fd < 0) return 1;
    QSocketNotifier stop(fd, QSocketNotifier::Read);
    QObject::connect(&stop, &QSocketNotifier::activated, &app, &QCoreApplication::quit);
    LinuxDaemon daemon;
    DaemonLocalServer server(&app);
    if (!server.initialize() || !KillSwitch::instance()->init()) return 1;
    QObject::connect(&app, &QCoreApplication::aboutToQuit, [&daemon]() { daemon.deactivate(); });
    return app.exec();
}
