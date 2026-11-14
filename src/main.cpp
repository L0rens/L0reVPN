#include <QtWidgets>
#include <QNetworkProxy>
#include <cmath>

// Vector mascot: scales cleanly and ships with the application, no image assets.
class Mascot final : public QWidget {
    QElapsedTimer clock;
    QTimer animation;
    bool active = false;
protected:
    void paintEvent(QPaintEvent *) override {
        QPainter p(this);
        p.setRenderHint(QPainter::Antialiasing);
        const qreal scale = qMin(width() / 280.0, height() / 180.0);
        p.translate((width()-280*scale)/2, (height()-180*scale)/2);
        p.scale(scale, scale);
        const qreal time = clock.elapsed()/1000.0;
        const QColor ink("#654768"), fur("#fff2fa"), pink("#f3a7cb"), lavender("#c9b6ef");
        auto ellipse = [&](QRectF r, QColor fill) { p.setBrush(fill); p.setPen(QPen(ink, 2.5)); p.drawEllipse(r); };
        auto shape = [&](const QPainterPath &path, QColor fill) { p.setBrush(fill); p.setPen(QPen(ink, 2.5, Qt::SolidLine, Qt::RoundCap, Qt::RoundJoin)); p.drawPath(path); };
        p.setPen(Qt::NoPen); p.setBrush(QColor("#eadcf3")); p.drawEllipse(QRectF(62,159,157,13));
        // Fluffy tail, gently swishing behind the hoodie.
        p.save(); p.translate(194,143); p.rotate(std::sin(time*1.6)*5);
        QPainterPath tail; tail.moveTo(0,0); tail.cubicTo(53,7,65,-44,38,-57); tail.cubicTo(52,-24,25,-17,0,-24); tail.closeSubpath(); shape(tail,fur); p.restore();
        QPainterPath hoodie; hoodie.moveTo(101,110); hoodie.cubicTo(74,115,71,143,79,164); hoodie.lineTo(193,164); hoodie.cubicTo(204,134,192,115,173,110); hoodie.closeSubpath(); shape(hoodie,lavender);
        QPainterPath hood; hood.moveTo(104,115); hood.quadTo(137,145,171,115); shape(hood,QColor("#e9d9f8"));
        // Large ears and soft face.
        QPainterPath head; head.moveTo(89,67); head.lineTo(81,17); head.quadTo(83,7,93,16); head.lineTo(119,42); head.quadTo(140,36,160,42); head.lineTo(187,16); head.quadTo(197,7,198,19); head.lineTo(190,67); head.cubicTo(212,116,182,130,140,130); head.cubicTo(96,130,68,111,89,67); head.closeSubpath(); shape(head,fur);
        QPainterPath earL; earL.moveTo(89,28); earL.lineTo(96,62); earL.lineTo(112,47); earL.closeSubpath(); shape(earL,pink);
        QPainterPath earR; earR.moveTo(189,28); earR.lineTo(168,47); earR.lineTo(183,62); earR.closeSubpath(); shape(earR,pink);
        QPainterPath fringe; fringe.moveTo(109,49); fringe.quadTo(128,34,151,41); fringe.lineTo(142,61); fringe.lineTo(134,52); fringe.lineTo(123,63); fringe.lineTo(126,48); shape(fringe,QColor("#e1c5ef"));
        p.setPen(Qt::NoPen); p.setBrush(QColor("#f9c5dd")); p.drawEllipse(QRectF(93,92,24,10)); p.drawEllipse(QRectF(163,92,24,10));
        p.setPen(QPen(ink,3,Qt::SolidLine,Qt::RoundCap));
        bool blink = (clock.elapsed()%4800) > 4600;
        if (blink) { p.drawLine(109,85,121,85); p.drawLine(159,85,171,85); }
        else { ellipse(QRectF(111,76,9,17),ink); ellipse(QRectF(160,76,9,17),ink); p.setPen(Qt::NoPen); p.setBrush(Qt::white); p.drawEllipse(QRectF(113,78,3,4)); p.drawEllipse(QRectF(162,78,3,4)); }
        QPainterPath nose; nose.moveTo(136,95); nose.quadTo(140,91,144,95); nose.lineTo(140,99); nose.closeSubpath(); shape(nose,pink);
        QPainterPath smile; smile.moveTo(128,102); smile.quadTo(133,110,140,102); smile.quadTo(147,110,152,102); p.setBrush(Qt::NoBrush); p.drawPath(smile);
        // Ribbon collar, sleeves and little paws.
        QPainterPath bow; bow.moveTo(140,131); bow.lineTo(126,124); bow.lineTo(126,139); bow.closeSubpath(); bow.moveTo(140,131); bow.lineTo(154,124); bow.lineTo(154,139); bow.closeSubpath(); shape(bow,pink); ellipse(QRectF(137,128,6,6),pink);
        ellipse(QRectF(80,141,31,24),QColor("#dfcef7")); ellipse(QRectF(169,141,31,24),QColor("#dfcef7"));
        ellipse(QRectF(89,142,24,20),fur); ellipse(QRectF(167,142,24,20),fur);
        p.setPen(Qt::NoPen); p.setBrush(pink); p.drawEllipse(QRectF(98,150,8,6)); p.drawEllipse(QRectF(174,150,8,6));
        // Floating heart changes colour when the core process is running.
        p.save(); p.translate(232,48+std::sin(time*2)*3);
        QPainterPath heart; heart.moveTo(0,6); heart.cubicTo(-22,-7,-11,-18,0,-9); heart.cubicTo(11,-18,22,-7,0,6); shape(heart,active?QColor("#df6ba9"):pink); p.restore();
        p.setPen(QPen(QColor("#ad8acb"),2,Qt::SolidLine,Qt::RoundCap)); p.drawLine(52,62,52,76); p.drawLine(45,69,59,69); p.drawLine(224,114,224,124); p.drawLine(219,119,229,119);
    }
public:
    explicit Mascot(QWidget *parent=nullptr):QWidget(parent) {
        setObjectName("mascot");
        setAttribute(Qt::WA_TranslucentBackground);
        setFixedHeight(172);
        setAccessibleName("Котик L0re в лавандовом худи с розовым бантом");
        setToolTip("L0re · твой пушистый компаньон");
        clock.start(); animation.setInterval(120);
        connect(&animation,&QTimer::timeout,this,[this]{if(isVisible())update();}); animation.start();
    }
    void setActive(bool running) { active=running; update(); }
};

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
    Mascot *mascot;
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
        connectButton->setEnabled(!profiles.isEmpty());
        connectButton->setToolTip(profiles.isEmpty() ? "Сначала импортируйте ссылку подключения сервера" : "Запустить локальный прокси");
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
        if (executable.isEmpty()) { executable=QStandardPaths::findExecutable("sing-box"); core->setText(executable); }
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
        setWindowTitle("L0reVPN · soft paws edition"); resize(1080,850); setMinimumSize(780,520);
        auto root = new QWidget; setCentralWidget(root); auto outer = new QHBoxLayout(root); outer->setContentsMargins(0,0,0,0); outer->setSpacing(0);
        auto side = new QFrame; side->setObjectName("sidebar"); side->setFixedWidth(260); auto sl = new QVBoxLayout(side); sl->setContentsMargins(22,30,22,24);
        auto brand = new QLabel("L0re<span style='color:#a9588b'>VPN</span>"); brand->setObjectName("brand"); sl->addWidget(brand);
        auto edition = new QLabel("♡  soft paws club"); edition->setObjectName("edition"); sl->addWidget(edition); sl->addSpacing(28); sl->addWidget(new QLabel("ТВОИ МАРШРУТЫ"));
        list = new QListWidget; sl->addWidget(list,1);
        auto import = new QPushButton("＋  Импорт VLESS"); sl->addWidget(import);
        auto remove = new QPushButton("Удалить профиль"); sl->addWidget(remove);
        auto privacy = new QLabel("/\\_/\\\n( ˶ᵔ ᵕ ᵔ˶ )\n\nЛокальные настройки\nБез аккаунта и телеметрии"); privacy->setWordWrap(true); sl->addSpacing(18); sl->addWidget(privacy); outer->addWidget(side);
        auto content = new QWidget;
        auto main = new QVBoxLayout(content); main->setContentsMargins(30,26,30,26); main->setSpacing(18);
        main->setSizeConstraint(QLayout::SetMinimumSize);
        auto scroll = new QScrollArea; scroll->setWidgetResizable(true); scroll->setFrameShape(QFrame::NoFrame);
        scroll->setWidget(content); outer->addWidget(scroll,1);
        auto heading = new QLabel("Мягкие лапки. Свой маршрут."); heading->setObjectName("heading"); main->addWidget(heading);
        auto sub = new QLabel("Пастельное настроение · Linux / Windows  ♡"); sub->setObjectName("muted"); main->addWidget(sub);
        auto card = new QFrame; card->setObjectName("card"); auto cl = new QVBoxLayout(card); cl->setContentsMargins(26,24,26,24);
        cl->setSizeConstraint(QLayout::SetMinimumSize);
        mascot = new Mascot; cl->addWidget(mascot);
        status = new QLabel("Отключено"); status->setAlignment(Qt::AlignCenter); status->setObjectName("status"); cl->addWidget(status);
        endpoint = new QLabel("Выберите профиль слева"); endpoint->setAlignment(Qt::AlignCenter); cl->addWidget(endpoint);
        connectButton = new QPushButton("♡  Подключить"); connectButton->setObjectName("primary"); cl->addSpacing(14); cl->addWidget(connectButton); main->addWidget(card);
        auto note = new QLabel("Режим приложения: локальный HTTP/SOCKS5-прокси 127.0.0.1:2080.\nУкажите его в браузере или приложении. Системный TUN пока не реализован."); note->setWordWrap(true); main->addWidget(note);
        auto form = new QHBoxLayout; protocol = new QComboBox;
        for (auto pair : QList<QPair<QString,QString>>{{"VLESS · Reality / TLS","vless"},{"VMess","vmess"},{"Trojan · TLS","trojan"},{"Shadowsocks","shadowsocks"},{"Hysteria 2 · QUIC","hysteria2"},{"TUIC · QUIC","tuic"},{"SOCKS5","socks"},{"HTTP CONNECT","http"}}) protocol->addItem(pair.first,pair.second);
        form->addWidget(protocol,1); auto add = new QPushButton("Создать профиль"); form->addWidget(add); main->addLayout(form);
        auto coreRow = new QHBoxLayout; core = new QLineEdit(settings.value("core",QStandardPaths::findExecutable("sing-box")).toString()); core->setPlaceholderText("Путь к sing-box / sing-box.exe"); auto browse = new QPushButton("Выбрать ядро"); coreRow->addWidget(core,1); coreRow->addWidget(browse); main->addLayout(coreRow);
        main->addWidget(new QLabel("ЖУРНАЛ ЯДРА")); logs = new QPlainTextEdit; logs->setReadOnly(true); logs->setMinimumHeight(110); logs->setMaximumBlockCount(600); main->addWidget(logs,1);
        setStyleSheet(R"(
            QWidget { background:#fcf7fd; color:#59415f; font-family:'Segoe UI','Noto Sans',sans-serif; font-size:13px; }
            QFrame#sidebar { background:qlineargradient(x1:0,y1:0,x2:0,y2:1,stop:0 #f9e4f0,stop:1 #eee6fb); border-right:1px solid #e5cfe5; }
            QFrame#sidebar QLabel { background:transparent; color:#7d6085; }
            QLabel#brand { font-size:32px; font-weight:800; color:#593d68; }
            QLabel#edition { color:#a9588b; font-weight:600; padding:5px 0; }
            QLabel#heading { font-size:25px; font-weight:700; color:#65416d; } QLabel#muted { color:#896e92; }
            QFrame#card { background:qlineargradient(x1:0,y1:0,x2:1,y2:1,stop:0 #fff1f7,stop:1 #eee6ff); border:1px solid #e5cde8; border-radius:26px; }
            QFrame#card QLabel { background:transparent; }
            QWidget#mascot { background:transparent; }
            QLabel#status { font-size:24px; font-weight:700; color:#70497b; }
            QPushButton { background:#f4e7f5; color:#69476e; border:1px solid #dec8e4; padding:11px 16px; border-radius:13px; }
            QPushButton:hover { background:#eddaef; border-color:#bb89b4; }
            QPushButton:pressed { background:#e2c7e8; }
            QPushButton:focus { border:2px solid #a567b5; }
            QPushButton:disabled { background:#f1eaf3; color:#a99cac; border-color:#e5dce9; }
            QPushButton#primary { background:qlineargradient(x1:0,y1:0,x2:1,y2:0,stop:0 #f6afd0,stop:1 #cbb5f2); color:#51325f; font-weight:700; font-size:16px; border:1px solid #d49cc9; border-radius:16px; }
            QPushButton#primary:hover { background:#efc5e8; }
            QPushButton#primary:disabled { background:#eee4f2; color:#a38ba9; border-color:#e1d1e7; }
            QListWidget { border:0; background:transparent; outline:0; }
            QListWidget::item { padding:15px 8px; border-radius:13px; margin-bottom:5px; }
            QListWidget::item:hover { background:#f8edf9; }
            QListWidget::item:selected { background:#e6d2f0; color:#633c76; }
            QLineEdit,QComboBox,QPlainTextEdit { color:#59415f; border:1px solid #dfcfe7; border-radius:11px; padding:9px; background:#fffbff; selection-background-color:#e5c5ed; selection-color:#51325f; }
            QLineEdit:focus,QComboBox:focus,QPlainTextEdit:focus { border-color:#b388c6; }
            QComboBox QAbstractItemView { background:#fffbff; color:#59415f; selection-background-color:#e5c5ed; }
            QPlainTextEdit { font-family:'Cascadia Code','DejaVu Sans Mono',monospace; font-size:12px; }
            QToolTip { background:#fff4fb; color:#65416d; border:1px solid #d9b9df; padding:6px; }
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
        connect(&process,&QProcess::started,this,[this]{mascot->setActive(true);status->setText("Ядро запущено");connectButton->setText("Отключить");connectButton->setEnabled(true);core->setEnabled(false);list->setEnabled(false);log("Процесс sing-box запущен. Это ещё не подтверждает доступность сервера; проверьте трафик через прокси.");});
        connect(&process,&QProcess::errorOccurred,this,[this](QProcess::ProcessError){log("Ошибка процесса: "+process.errorString());if(process.state()==QProcess::NotRunning){status->setText("Ошибка запуска");connectButton->setEnabled(true);}});
        connect(&process,qOverload<int,QProcess::ExitStatus>(&QProcess::finished),this,[this](int code,QProcess::ExitStatus){mascot->setActive(false);status->setText(stopping?"Отключено":"Ядро остановлено");connectButton->setText("♡  Подключить");connectButton->setEnabled(true);core->setEnabled(true);list->setEnabled(true);log(QString("Ядро завершено, код %1").arg(code));QFile::remove(runtime.filePath("config.json"));});
        log("L0reVPN готов. Добавьте профиль и выберите ядро sing-box.");
    }
    void closeEvent(QCloseEvent *event) override {
        if(process.state()!=QProcess::NotRunning){process.terminate();if(!process.waitForFinished(2000)){process.kill();process.waitForFinished(1000);}}
        QMainWindow::closeEvent(event);
    }
};
int main(int argc,char **argv){QApplication app(argc,argv);app.setApplicationName("L0reVPN");Window window;window.show();return app.exec();}
