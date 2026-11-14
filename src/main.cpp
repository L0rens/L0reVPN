#include <QtWidgets>
#include <QNetworkProxy>

// The UI never executes shell commands. Protocol implementations belong to sing-box.
class Window final : public QMainWindow {
    QSettings settings{"L0reVPN", "L0reVPN"};
    QJsonArray profiles;
    QListWidget *list;
    QLabel *status, *endpoint;
    QPushButton *connectButton;
    QPlainTextEdit *logs;
    QLineEdit *core;
    QComboBox *protocol;
    QProcess process;
    QTemporaryDir runtime;
    bool stopping = false;

    void log(const QString &s) { logs->appendPlainText(QTime::currentTime().toString("HH:mm:ss  ") + s); }
    void save() { settings.setValue("profiles", QJsonDocument(profiles).toJson(QJsonDocument::Compact)); }
    bool idle() {
        if (process.state() == QProcess::NotRunning) return true;
        QMessageBox::information(this, "L0reVPN", "Сначала отключите активное подключение."); return false;
    }
    void refresh() {
        int old = list->currentRow(); list->clear();
        for (auto p : profiles) {
            auto o = p.toObject();
            list->addItem(o["name"].toString() + "\n" + o["type"].toString().toUpper() + "  ·  " + o["server"].toString());
        }
        if (!profiles.isEmpty()) list->setCurrentRow(qBound(0, old, int(profiles.size()) - 1));
        save();
    }
    void addProfile() {
        if (!idle()) return;
        QDialog dialog(this); dialog.setWindowTitle("Новый профиль"); dialog.resize(570, 520);
        QVBoxLayout layout(&dialog);
        QLabel help("Вставьте outbound-объект sing-box. Ключи сохраняются локально в настройках приложения.\nДля TLS оставляйте проверку сертификата включённой.");
        help.setWordWrap(true); layout.addWidget(&help);
        QLineEdit name; name.setPlaceholderText("Название профиля"); layout.addWidget(&name);
        QPlainTextEdit json;
        QString type = protocol->currentData().toString();
        QJsonObject example{{"type", type}, {"tag", "proxy"}, {"server", "example.com"}, {"server_port", 443}};
        if (type == "vless" || type == "vmess") example["uuid"] = "YOUR-UUID";
        if (type == "trojan" || type == "hysteria2" || type == "tuic" || type == "shadowsocks") example["password"] = "YOUR-PASSWORD";
        if (type == "tuic") { example["uuid"] = "YOUR-UUID"; example["congestion_control"] = "bbr"; }
        if (type == "shadowsocks") example["method"] = "2022-blake3-aes-128-gcm";
        if (type != "shadowsocks" && type != "socks" && type != "http") example["tls"] = QJsonObject{{"enabled", true}, {"server_name", "example.com"}};
        json.setPlainText(QJsonDocument(example).toJson(QJsonDocument::Indented)); layout.addWidget(&json);
        QDialogButtonBox buttons(QDialogButtonBox::Save | QDialogButtonBox::Cancel);
        layout.addWidget(&buttons); QObject::connect(&buttons, &QDialogButtonBox::rejected, &dialog, &QDialog::reject);
        QObject::connect(&buttons, &QDialogButtonBox::accepted, &dialog, [&] {
            QJsonParseError error; auto doc = QJsonDocument::fromJson(json.toPlainText().toUtf8(), &error);
            if (error.error != QJsonParseError::NoError || !doc.isObject()) { QMessageBox::warning(&dialog, "JSON", "Нужен корректный JSON-объект outbound."); return; }
            auto o = doc.object();
            QStringList supported{"vless","vmess","trojan","shadowsocks","hysteria2","tuic","socks","http"};
            int port = o["server_port"].toInt();
            if (!supported.contains(o["type"].toString()) || o["server"].toString().isEmpty() || port < 1 || port > 65535) {
                QMessageBox::warning(&dialog, "Профиль", "Проверьте type, server и server_port (1–65535)."); return;
            }
            profiles.append(QJsonObject{{"name", name.text().trimmed().isEmpty() ? o["server"].toString() : name.text().trimmed()}, {"type", o["type"]}, {"server", o["server"]}, {"outbound", o}});
            refresh(); list->setCurrentRow(profiles.size()-1); dialog.accept();
        }); dialog.exec();
    }
    void importLink() {
        if (!idle()) return;
        bool ok; QString value = QInputDialog::getText(this, "Импорт VLESS", "Ссылка vless://", QLineEdit::Normal, "", &ok).trimmed();
        if (!ok || value.isEmpty()) return;
        QUrl u(value); QUrlQuery q(u);
        if (u.scheme() != "vless" || u.host().isEmpty() || u.port() < 1 || u.port() > 65535 || QUuid(u.userName()).isNull()) { QMessageBox::warning(this, "Импорт", "Нужна VLESS-ссылка с UUID, адресом и портом."); return; }
        QString transport = q.queryItemValue("type"), security = q.queryItemValue("security");
        if ((!transport.isEmpty() && transport != "tcp" && transport != "ws" && transport != "grpc") || (!security.isEmpty() && security != "none" && security != "tls" && security != "reality")) {
            QMessageBox::warning(this, "Импорт", "Эта ссылка использует неподдерживаемый импортом транспорт или TLS. Используйте JSON outbound, совместимый с вашим ядром."); return;
        }
        QJsonObject out{{"type","vless"},{"server",u.host()},{"server_port",u.port()},{"uuid",u.userName()}};
        if (q.hasQueryItem("flow")) out["flow"] = q.queryItemValue("flow");
        if (security == "tls" || security == "reality") {
            QJsonObject tls{{"enabled",true},{"server_name",q.queryItemValue("sni")}};
            if (q.hasQueryItem("fp") || security == "reality") tls["utls"] = QJsonObject{{"enabled",true},{"fingerprint",q.queryItemValue("fp").isEmpty() ? "chrome" : q.queryItemValue("fp")}};
            if (security == "reality") {
                if (q.queryItemValue("pbk").isEmpty() || q.queryItemValue("sni").isEmpty()) { QMessageBox::warning(this,"Reality","В ссылке отсутствует pbk или sni."); return; }
                tls["reality"] = QJsonObject{{"enabled",true},{"public_key",q.queryItemValue("pbk")},{"short_id",q.queryItemValue("sid")}};
            }
            if (q.hasQueryItem("alpn")) tls["alpn"] = QJsonArray::fromStringList(q.queryItemValue("alpn").split(','));
            out["tls"] = tls;
        }
        if (transport == "ws") {
            QJsonObject t{{"type","ws"},{"path",q.queryItemValue("path", QUrl::FullyDecoded)}};
            if (q.hasQueryItem("host")) t["headers"] = QJsonObject{{"Host",q.queryItemValue("host")}};
            out["transport"] = t;
        } else if (transport == "grpc") out["transport"] = QJsonObject{{"type","grpc"},{"service_name",q.queryItemValue("serviceName")}};
        profiles.append(QJsonObject{{"name",u.fragment().isEmpty() ? u.host() : u.fragment()}, {"type","vless"},{"server",u.host()},{"outbound",out}}); refresh(); list->setCurrentRow(profiles.size()-1);
        log("VLESS-профиль импортирован.");
    }
    void toggle() {
        if (process.state() != QProcess::NotRunning) {
            stopping = true; status->setText("Отключение…"); connectButton->setEnabled(false); process.terminate();
            QTimer::singleShot(2500, &process, [this] { if (stopping && process.state() != QProcess::NotRunning) process.kill(); }); return;
        }
        int row = list->currentRow(); if (row < 0) { log("Добавьте и выберите профиль."); return; }
        QString executable = core->text().trimmed();
        if (!QFileInfo(executable).isExecutable()) { QMessageBox::warning(this,"Ядро","Выберите исполняемый файл sing-box. Ядро скачивается отдельно из официального репозитория."); return; }
        if (!runtime.isValid()) { log("Не удалось создать временный каталог."); return; }
        auto out = profiles[row].toObject()["outbound"].toObject(); out["tag"] = "proxy";
        QJsonObject config{{"log",QJsonObject{{"level","info"},{"timestamp",true}}},
            {"inbounds",QJsonArray{QJsonObject{{"type","mixed"},{"tag","local"},{"listen","127.0.0.1"},{"listen_port",2080}}}},
            {"outbounds",QJsonArray{out}}, {"route",QJsonObject{{"final","proxy"}}}};
        QString path = runtime.filePath("config.json"); QFile file(path);
        if (!file.open(QIODevice::WriteOnly | QIODevice::Truncate)) { log("Не удалось записать конфигурацию."); return; }
        file.setPermissions(QFileDevice::ReadOwner | QFileDevice::WriteOwner);
        auto bytes = QJsonDocument(config).toJson();
        if (file.write(bytes) != bytes.size()) { file.close(); log("Ошибка записи конфигурации."); return; } file.close();
        settings.setValue("core",executable); stopping = false;
        status->setText("Запуск ядра…"); connectButton->setEnabled(false);
        process.setProgram(executable); process.setArguments({"run","-c",path}); process.start();
    }
public:
    Window() {
        setWindowTitle("L0reVPN · 0.1"); resize(1080,740); setMinimumSize(820,620);
        auto root = new QWidget; setCentralWidget(root); auto outer = new QHBoxLayout(root); outer->setContentsMargins(0,0,0,0); outer->setSpacing(0);
        auto side = new QFrame; side->setObjectName("sidebar"); side->setFixedWidth(260); auto sl = new QVBoxLayout(side); sl->setContentsMargins(22,30,22,24);
        auto brand = new QLabel("L0re<span style='color:#8bf0bc'>VPN</span>"); brand->setObjectName("brand"); sl->addWidget(brand);
        sl->addWidget(new QLabel("ЛИЧНАЯ СЕТЬ / 01")); sl->addSpacing(30); sl->addWidget(new QLabel("ПРОФИЛИ"));
        list = new QListWidget; sl->addWidget(list,1);
        auto import = new QPushButton("＋  Импорт VLESS"); sl->addWidget(import);
        auto remove = new QPushButton("Удалить профиль"); sl->addWidget(remove);
        auto privacy = new QLabel("Локальные настройки\nБез аккаунта и телеметрии"); privacy->setWordWrap(true); sl->addSpacing(18); sl->addWidget(privacy); outer->addWidget(side);
        auto main = new QVBoxLayout; main->setContentsMargins(38,30,38,28); main->setSpacing(18); outer->addLayout(main,1);
        auto heading = new QLabel("Твой маршрут. Твои правила."); heading->setObjectName("heading"); main->addWidget(heading);
        auto sub = new QLabel("Управление подключениями · Linux / Windows"); sub->setObjectName("muted"); main->addWidget(sub);
        auto card = new QFrame; card->setObjectName("card"); auto cl = new QVBoxLayout(card); cl->setContentsMargins(26,24,26,24);
        auto icon = new QLabel("◉"); icon->setAlignment(Qt::AlignCenter); icon->setStyleSheet("font-size:64px;color:#8bf0bc;"); cl->addWidget(icon);
        status = new QLabel("Отключено"); status->setAlignment(Qt::AlignCenter); status->setObjectName("status"); cl->addWidget(status);
        endpoint = new QLabel("Выберите профиль слева"); endpoint->setAlignment(Qt::AlignCenter); cl->addWidget(endpoint);
        connectButton = new QPushButton("Подключить"); connectButton->setObjectName("primary"); cl->addSpacing(14); cl->addWidget(connectButton); main->addWidget(card);
        auto note = new QLabel("Режим приложения: локальный HTTP/SOCKS5-прокси 127.0.0.1:2080.\nУкажите его в браузере или приложении. Системный TUN пока не реализован."); note->setWordWrap(true); main->addWidget(note);
        auto form = new QHBoxLayout; protocol = new QComboBox;
        for (auto pair : QList<QPair<QString,QString>>{{"VLESS · Reality / TLS","vless"},{"VMess","vmess"},{"Trojan · TLS","trojan"},{"Shadowsocks","shadowsocks"},{"Hysteria 2 · QUIC","hysteria2"},{"TUIC · QUIC","tuic"},{"SOCKS5","socks"},{"HTTP CONNECT","http"}}) protocol->addItem(pair.first,pair.second);
        form->addWidget(protocol,1); auto add = new QPushButton("Создать профиль"); form->addWidget(add); main->addLayout(form);
        auto coreRow = new QHBoxLayout; core = new QLineEdit(settings.value("core").toString()); core->setPlaceholderText("Путь к sing-box / sing-box.exe"); auto browse = new QPushButton("Выбрать ядро"); coreRow->addWidget(core,1); coreRow->addWidget(browse); main->addLayout(coreRow);
        main->addWidget(new QLabel("ЖУРНАЛ ЯДРА")); logs = new QPlainTextEdit; logs->setReadOnly(true); logs->setMaximumBlockCount(600); main->addWidget(logs,1);
        setStyleSheet(R"(
            QWidget { background:#11151c; color:#dce4ef; font-family:'Segoe UI','Noto Sans',sans-serif; font-size:13px; }
            QFrame#sidebar { background:#191f29; border-right:1px solid #29313e; }
            QFrame#sidebar QLabel { background:transparent; color:#8d9bad; }
            QLabel#brand { font-size:32px; font-weight:800; color:#fff; }
            QLabel#heading { font-size:25px; font-weight:700; } QLabel#muted { color:#8d9bad; }
            QFrame#card { background:#1b2430; border:1px solid #334254; border-radius:18px; }
            QFrame#card QLabel { background:transparent; } QLabel#status { font-size:24px; font-weight:700; }
            QPushButton { background:#273343; border:1px solid #39485c; padding:11px 16px; border-radius:8px; }
            QPushButton:hover { background:#34475b; } QPushButton:disabled { color:#778394; }
            QPushButton#primary { background:#8bf0bc; color:#10251b; font-weight:700; font-size:16px; border:0; }
            QPushButton#primary:hover { background:#b1ffd7; }
            QListWidget { border:0; background:transparent; outline:0; } QListWidget::item { padding:15px 8px; border-radius:8px; }
            QListWidget::item:selected { background:#2c3d49; color:#8bf0bc; }
            QLineEdit,QComboBox,QPlainTextEdit { border:1px solid #334254; border-radius:7px; padding:9px; background:#151c26; }
            QPlainTextEdit { font-family:'Cascadia Code','DejaVu Sans Mono',monospace; font-size:12px; }
        )");
        profiles = QJsonDocument::fromJson(settings.value("profiles").toByteArray()).array(); refresh();
        connect(list,&QListWidget::currentRowChanged,this,[this](int row){ if(row>=0) endpoint->setText(profiles[row].toObject()["server"].toString()); else endpoint->setText("Выберите профиль слева"); });
        if(list->currentRow()>=0) endpoint->setText(profiles[list->currentRow()].toObject()["server"].toString());
        connect(import,&QPushButton::clicked,this,[this]{importLink();}); connect(add,&QPushButton::clicked,this,[this]{addProfile();});
        connect(remove,&QPushButton::clicked,this,[this]{if(!idle())return; int r=list->currentRow(); if(r>=0 && QMessageBox::question(this,"Удаление","Удалить выбранный профиль?")==QMessageBox::Yes){profiles.removeAt(r);refresh();}});
        connect(browse,&QPushButton::clicked,this,[this]{auto p=QFileDialog::getOpenFileName(this,"Выберите sing-box");if(!p.isEmpty())core->setText(p);});
        connect(connectButton,&QPushButton::clicked,this,[this]{toggle();});
        process.setProcessChannelMode(QProcess::MergedChannels);
        connect(&process,&QProcess::readyReadStandardOutput,this,[this]{log(QString::fromUtf8(process.readAllStandardOutput()));});
        connect(&process,&QProcess::started,this,[this]{status->setText("Ядро запущено");connectButton->setText("Отключить");connectButton->setEnabled(true);core->setEnabled(false);list->setEnabled(false);log("Процесс sing-box запущен. Это ещё не подтверждает доступность сервера; проверьте трафик через прокси.");});
        connect(&process,&QProcess::errorOccurred,this,[this](QProcess::ProcessError){log("Ошибка процесса: "+process.errorString());if(process.state()==QProcess::NotRunning){status->setText("Ошибка запуска");connectButton->setEnabled(true);}});
        connect(&process,qOverload<int,QProcess::ExitStatus>(&QProcess::finished),this,[this](int code,QProcess::ExitStatus){status->setText(stopping?"Отключено":"Ядро остановлено");connectButton->setText("Подключить");connectButton->setEnabled(true);core->setEnabled(true);list->setEnabled(true);log(QString("Ядро завершено, код %1").arg(code));QFile::remove(runtime.filePath("config.json"));});
        log("L0reVPN готов. Добавьте профиль и выберите ядро sing-box.");
    }
    void closeEvent(QCloseEvent *event) override {
        if(process.state()!=QProcess::NotRunning){process.terminate();if(!process.waitForFinished(2000)){process.kill();process.waitForFinished(1000);}}
        QMainWindow::closeEvent(event);
    }
};
int main(int argc,char **argv){QApplication app(argc,argv);app.setApplicationName("L0reVPN");Window window;window.show();return app.exec();}
